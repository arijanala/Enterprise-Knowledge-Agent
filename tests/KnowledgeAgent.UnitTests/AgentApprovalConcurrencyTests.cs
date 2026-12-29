using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// Two administrators can click at the same instant. Both the decision and the requeue are
/// conditional store transitions, so only one request can act on a pending approval or a waiting run.
/// </summary>
public sealed class AgentApprovalConcurrencyTests
{
    [Fact]
    public async Task ConcurrentDecisionsProduceExactlyOneWinner()
    {
        var store = new InMemoryAgentRunStore();
        var now = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        await store.SaveRunAsync(new AgentRun(runId, "tenant-a", "alice", "restart payments-api",
            AgentRunStatus.WaitingForApproval, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now), default);
        var approval = new ApprovalRequest(Guid.NewGuid(), runId, "tenant-a", "restart_service",
            "hash", """{"service":"payments-api"}""", "alice", ApprovalDecision.Pending, now);
        await store.SaveApprovalAsync(approval, default);

        var attempts = Enumerable.Range(0, 8).Select(index =>
            store.TryDecideApprovalAsync(approval.Id, "tenant-a",
                index % 2 == 0 ? ApprovalDecision.Approved : ApprovalDecision.Rejected,
                $"admin-{index}", DateTimeOffset.UtcNow, "comment", "fingerprint", default)).ToArray();
        var outcomes = await Task.WhenAll(attempts);

        Assert.Equal(1, outcomes.Count(recorded => recorded));
        var stored = await store.GetApprovalAsync(approval.Id, "tenant-a", default);
        Assert.NotEqual(ApprovalDecision.Pending, stored!.Decision);
        Assert.StartsWith("admin-", stored.DecidedBy);
        Assert.Equal("comment", stored.Comment);
    }

    [Fact]
    public async Task AWaitingRunIsRequeuedOnlyOnce()
    {
        var store = new InMemoryAgentRunStore();
        var now = DateTimeOffset.UtcNow;
        var run = new AgentRun(Guid.NewGuid(), "tenant-a", "alice", "restart payments-api",
            AgentRunStatus.WaitingForApproval, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now);
        await store.SaveRunAsync(run, default);

        Assert.True(await store.TryRequeueForResumeAsync(run.Id, "tenant-a", now, default));
        Assert.False(await store.TryRequeueForResumeAsync(run.Id, "tenant-a", now, default));

        var queued = await store.GetRunAsync(run.Id, "tenant-a", default);
        Assert.Equal(AgentRunStatus.Queued, queued!.Status);
        Assert.Equal(8, queued.MaxSteps);
    }

    [Fact]
    public async Task ACancelledRunIsNotRequeued()
    {
        var store = new InMemoryAgentRunStore();
        var now = DateTimeOffset.UtcNow;
        var run = new AgentRun(Guid.NewGuid(), "tenant-a", "alice", "restart payments-api",
            AgentRunStatus.Cancelled, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now);
        await store.SaveRunAsync(run, default);

        Assert.False(await store.TryRequeueForResumeAsync(run.Id, "tenant-a", now, default));
        Assert.Equal(AgentRunStatus.Cancelled, (await store.GetRunAsync(run.Id, "tenant-a", default))!.Status);
    }
}
