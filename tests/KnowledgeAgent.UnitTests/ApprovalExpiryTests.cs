using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// An approval is a time-bounded authorization. These tests pin both halves of that promise: a
/// decision taken after the window is refused, and an approved call that outlives the window is
/// never executed — the second is the half that a decision-time check alone cannot cover.
/// </summary>
public sealed class ApprovalExpiryTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    private static readonly DateTimeOffset Start = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PendingApprovalThatOutlivesTheWindowIsExpiredAndTheRunFails()
    {
        var clock = new TestClock(Start);
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool, clock,
            Tool("restart_service", "payments-api"), Answer("done"));

        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        Assert.Equal(0, tool.Calls);

        clock.Advance(TimeSpan.FromHours(73));
        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, resumed.Status);
        Assert.Equal(ApprovalPolicy.ExpiredFailureReason, resumed.FailureReason);
        Assert.Equal(0, tool.Calls);

        var approval = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Expired, approval.Decision);
        Assert.Equal("system", approval.DecidedBy);
        Assert.Equal(ApprovalPolicy.ExpiredComment, approval.Comment);
    }

    [Fact]
    public async Task ApprovedCallThatOutlivesTheWindowIsNeverExecuted()
    {
        var clock = new TestClock(Start);
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool, clock,
            Tool("restart_service", "payments-api"), Answer("done"));

        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        // The decision is real, but it arrives after the window. Executing the stored call now would
        // be exactly the stale side effect the gate exists to prevent.
        clock.Advance(TimeSpan.FromHours(73));
        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, resumed.Status);
        Assert.Equal(ApprovalPolicy.ExpiredFailureReason, resumed.FailureReason);
        Assert.Equal(0, tool.Calls);

        // The expiry is conditional, so it cannot overwrite a decision that landed first: the admin's
        // approval stays on record and only the execution is refused.
        var stored = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Approved, stored.Decision);
        Assert.Equal("admin", stored.DecidedBy);
        Assert.Null(stored.ExecutedAt);
    }

    [Fact]
    public async Task ApprovedCallInsideTheWindowExecutesExactlyOnce()
    {
        var clock = new TestClock(Start);
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool, clock,
            Tool("restart_service", "payments-api"), Answer("done"));

        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        clock.Advance(TimeSpan.FromHours(1));
        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, resumed.Status);
        Assert.Equal(1, tool.Calls);
        Assert.NotNull(Assert.Single(store.Approvals).ExecutedAt);
    }

    [Fact]
    public async Task ExpirySweepRetiresTheApprovalAndFailsTheWaitingRun()
    {
        var store = new InMemoryAgentRunStore();
        var now = Start;
        var waiting = new AgentRun(Guid.NewGuid(), "tenant-a", "alice", "restart the payment API",
            AgentRunStatus.WaitingForApproval, StepsUsed: 1, MaxSteps: 8,
            CreatedAt: now.AddHours(-80), UpdatedAt: now.AddHours(-80));
        await store.SaveRunAsync(waiting, default);
        await store.SaveApprovalAsync(new ApprovalRequest(Guid.NewGuid(), waiting.Id, "tenant-a",
            "restart_service", "hash", """{"service":"payments-api"}""", "alice",
            ApprovalDecision.Pending, now.AddHours(-80)), default);

        var audit = new RecordingAuditLog();
        var recovery = new AgentRunRecovery(store, audit,
            Options.Create(new AgentOptions { ApprovalExpiryHours = 72 }),
            new FixedTimeProvider(now), NullLogger<AgentRunRecovery>.Instance);

        var count = await recovery.ExpireStaleApprovalsAsync(default);

        Assert.Equal(1, count);
        var failed = await store.GetRunAsync(waiting.Id, "tenant-a", default);
        Assert.NotNull(failed);
        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal(ApprovalPolicy.ExpiredFailureReason, failed.FailureReason);
        Assert.Equal(now, failed.CompletedAt);
        Assert.Equal(ApprovalDecision.Expired, Assert.Single(store.Approvals).Decision);

        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
                                       step.Summary == ApprovalPolicy.ExpiredMessage);

        var entry = Assert.Single(audit.Entries);
        Assert.Equal("system", entry.ActorId);
        Assert.Equal("agent.approval.expired", entry.Action);
        Assert.Equal("agent_run", entry.ResourceType);
        Assert.Equal(waiting.Id.ToString(), entry.ResourceId);

        // The same sweep cannot expire the already-retired approval twice.
        Assert.Equal(0, await recovery.ExpireStaleApprovalsAsync(default));
    }

    [Fact]
    public async Task BacklogReportsTheOldestPendingApprovalAge()
    {
        var store = new InMemoryAgentRunStore();
        var now = Start;
        await store.SaveApprovalAsync(new ApprovalRequest(Guid.NewGuid(), Guid.NewGuid(), "tenant-a",
            "restart_service", "hash", "{}", "alice", ApprovalDecision.Pending, now.AddHours(-5)), default);

        var backlog = await store.GetBacklogAsync(now, default);

        Assert.Equal(1, backlog.PendingApprovals);
        Assert.Equal(5 * 3600, backlog.OldestPendingApprovalAgeSeconds, precision: 0);
    }

    private static StubTool RestartTool() =>
        new("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);

    private static AgentRunner CreateRunner(
        IAgentRunStore store, IAgentTool tool, TimeProvider clock, params string[] responses) =>
        new(store, new ToolRegistry([tool]), new ScriptedAgentModel(responses),
            Options.Create(new AgentOptions
            {
                MaxSteps = 4,
                TimeoutSeconds = 30,
                ApprovalExpiryHours = 72
            }),
            clock, NullLogger<AgentRunner>.Instance);

    private static string Tool(string name, string service) =>
        JsonSerializer.Serialize(new
        {
            thought = "restart it",
            action = "tool",
            tool = name,
            arguments = new Dictionary<string, string> { ["service"] = service }
        });

    private static string Answer(string answer) =>
        JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class RecordingAuditLog : IAuditLog
    {
        public List<AuditEntry> Entries { get; } = [];

        public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
            string? resourceId, string? detail, string? correlationId, CancellationToken ct)
        {
            Entries.Add(new AuditEntry(Guid.NewGuid(), actorId, action, resourceType, resourceId, detail,
                correlationId, Start));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>(Entries.Take(take).ToArray());

        public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.CompletedTask;
    }
}
