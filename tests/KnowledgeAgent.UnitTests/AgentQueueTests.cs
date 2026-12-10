using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentQueueTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    [Fact]
    public async Task EnqueueWritesAQueuedRunAndClaimMovesItToRunning()
    {
        var store = new InMemoryAgentRunStore();
        var queue = new AgentRunQueue(store, Options.Create(new AgentOptions()), TimeProvider.System);

        var run = await queue.EnqueueAsync(new StartAgentRun("check payments-api"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Queued, run.Status);
        Assert.Equal(0, run.StepsUsed);
        Assert.Empty(await store.ListStepsAsync(run.Id, default));

        var claimed = await queue.ClaimNextAsync(default);

        Assert.NotNull(claimed);
        Assert.Equal(run.Id, claimed!.Id);
        Assert.Equal(AgentRunStatus.Running, claimed.Status);
        Assert.Equal(["alice"], claimed.ScopeUserIds!);
        Assert.Equal(["engineering"], claimed.ScopeGroups!);
        Assert.Equal(["employee"], claimed.ScopeRoles!);
        var documentId = Guid.NewGuid();
        Assert.True(claimed.ToAccessScope().CanRead(
            new DocumentRecord(documentId, "tenant-a", "runbook.md", "General", "key",
                DocumentState.Ready, DateTimeOffset.UtcNow, "text/markdown", 10, "hash", null, 1,
                DateTimeOffset.UtcNow),
            [new DocumentGrant(documentId, PrincipalType.Group, "engineering", PermissionLevel.Read)]));
    }

    [Fact]
    public async Task AnEmptyQueueClaimsNothingAndAShortGoalIsRejected()
    {
        var store = new InMemoryAgentRunStore();
        var queue = new AgentRunQueue(store, Options.Create(new AgentOptions()), TimeProvider.System);

        Assert.Null(await queue.ClaimNextAsync(default));
        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            queue.EnqueueAsync(new StartAgentRun("hi"), "alice", Scope, default));
    }

    [Fact]
    public async Task AQueuedRunCanBeCancelledBeforeItStarts()
    {
        var store = new InMemoryAgentRunStore();
        var queue = new AgentRunQueue(store, Options.Create(new AgentOptions()), TimeProvider.System);
        var run = await queue.EnqueueAsync(new StartAgentRun("check payments-api"), "alice", Scope, default);

        var cancelled = await store.CancelAsync(run.Id, "tenant-a", "alice", DateTimeOffset.UtcNow, default);

        Assert.NotNull(cancelled);
        Assert.Equal(AgentRunStatus.Cancelled, cancelled!.Status);
        Assert.Equal("cancelled_by_user", cancelled.FailureReason);
        Assert.Null(await queue.ClaimNextAsync(default));
    }
}
