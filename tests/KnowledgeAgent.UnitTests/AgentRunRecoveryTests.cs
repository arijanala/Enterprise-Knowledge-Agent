using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentRunRecoveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FailsRunsThatExceededTheLeaseAndAuditsEachOne()
    {
        var store = new InMemoryAgentRunStore();
        var stale = Run("tenant-a", AgentRunStatus.Running, Now.AddMinutes(-10));
        var completed = Run("tenant-a", AgentRunStatus.Completed, Now.AddMinutes(-10));
        await store.SaveRunAsync(stale, default);
        await store.SaveRunAsync(completed, default);
        var audit = new RecordingAuditLog();
        var recovery = CreateRecovery(store, audit);

        var count = await recovery.RecoverStaleAsync(default);

        Assert.Equal(1, count);
        var recovered = await store.GetRunAsync(stale.Id, "tenant-a", default);
        Assert.NotNull(recovered);
        Assert.Equal(AgentRunStatus.Failed, recovered.Status);
        Assert.Equal(AgentRunRecovery.InterruptedFailureReason, recovered.FailureReason);
        Assert.Equal(Now, recovered.CompletedAt);
        Assert.Equal(Now, recovered.UpdatedAt);

        var untouched = await store.GetRunAsync(completed.Id, "tenant-a", default);
        Assert.Equal(AgentRunStatus.Completed, untouched!.Status);

        var entry = Assert.Single(audit.Entries);
        Assert.Equal("system", entry.ActorId);
        Assert.Equal("agent.run.recovered", entry.Action);
        Assert.Equal("agent_run", entry.ResourceType);
        Assert.Equal(stale.Id.ToString(), entry.ResourceId);
        Assert.Contains("300", entry.Detail);
    }

    [Fact]
    public async Task LeavesRunsInsideTheLeaseAndWaitingRunsAlone()
    {
        var store = new InMemoryAgentRunStore();
        var fresh = Run("tenant-a", AgentRunStatus.Running, Now.AddMinutes(-1));
        var waiting = Run("tenant-a", AgentRunStatus.WaitingForApproval, Now.AddHours(-2));
        await store.SaveRunAsync(fresh, default);
        await store.SaveRunAsync(waiting, default);

        var count = await CreateRecovery(store, new RecordingAuditLog()).RecoverStaleAsync(default);

        Assert.Equal(0, count);
        Assert.Equal(AgentRunStatus.Running, (await store.GetRunAsync(fresh.Id, "tenant-a", default))!.Status);
        Assert.Equal(AgentRunStatus.WaitingForApproval,
            (await store.GetRunAsync(waiting.Id, "tenant-a", default))!.Status);
    }

    [Fact]
    public async Task TreatsMissingUpdatedAtAsStaleFromCreation()
    {
        var store = new InMemoryAgentRunStore();
        var legacy = new AgentRun(Guid.NewGuid(), "tenant-a", "alice", "check payments",
            AgentRunStatus.Running, 0, 8, Now.AddHours(-1), UpdatedAt: null);
        await store.SaveRunAsync(legacy, default);

        var count = await CreateRecovery(store, new RecordingAuditLog()).RecoverStaleAsync(default);

        Assert.Equal(1, count);
        Assert.Equal(AgentRunStatus.Failed, (await store.GetRunAsync(legacy.Id, "tenant-a", default))!.Status);
    }

    [Fact]
    public async Task RecoversEachRunOnlyOnce()
    {
        var store = new InMemoryAgentRunStore();
        await store.SaveRunAsync(Run("tenant-a", AgentRunStatus.Running, Now.AddMinutes(-10)), default);
        var audit = new RecordingAuditLog();
        var recovery = CreateRecovery(store, audit);

        Assert.Equal(1, await recovery.RecoverStaleAsync(default));
        Assert.Equal(0, await recovery.RecoverStaleAsync(default));
        Assert.Single(audit.Entries);
    }

    private static AgentRunRecovery CreateRecovery(InMemoryAgentRunStore store, RecordingAuditLog audit) =>
        new(store, audit, Options.Create(new AgentOptions { RunLeaseSeconds = 300 }),
            new FixedTimeProvider(Now), NullLogger<AgentRunRecovery>.Instance);

    private static AgentRun Run(string tenantId, AgentRunStatus status, DateTimeOffset updatedAt) =>
        new(Guid.NewGuid(), tenantId, "alice", "payments-api is returning 503s", status,
            StepsUsed: 1, MaxSteps: 8, CreatedAt: updatedAt.AddMinutes(-1), UpdatedAt: updatedAt);

    private sealed class RecordingAuditLog : IAuditLog
    {
        public List<AuditEntry> Entries { get; } = [];

        public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
            string? resourceId, string? detail, string? correlationId, CancellationToken ct)
        {
            Entries.Add(new AuditEntry(Guid.NewGuid(), actorId, action, resourceType, resourceId, detail,
                correlationId, Now));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>(Entries.Take(take).ToArray());

        public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.CompletedTask;
    }
}
