using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// A delegation runs up to three specialist model calls after the parent's last heartbeat. Without
/// heartbeats inside that loop the lease can expire while the run is still making progress, and the
/// recovery sweep fails a live run.
/// </summary>
public sealed class AgentLeaseHeartbeatTests
{
    private const int LeaseSeconds = 300;
    private static readonly TimeSpan ModelCallDuration = TimeSpan.FromSeconds(90);

    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    [Fact]
    public async Task ASlowDelegationKeepsHeartbeatingInsideTheLease()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
        var store = new RecordingStore(clock);
        var runner = new AgentRunner(
            store,
            new ToolRegistry([new StubTool("search_runbooks",
                parameters: [new ToolParameter("query", "string", "the search query")])]),
            new SlowDelegationModel(clock, ModelCallDuration),
            Options.Create(new AgentOptions
            {
                MaxSteps = 6,
                TimeoutSeconds = 600,
                RunLeaseSeconds = LeaseSeconds
            }),
            clock,
            NullLogger<AgentRunner>.Instance);

        var run = await runner.StartAsync(new StartAgentRun("find the payments runbook"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var heartbeats = store.Heartbeats;
        Assert.True(heartbeats.Count >= 4, $"expected sub-agent heartbeats, saw {heartbeats.Count}");
        var gaps = heartbeats.Zip(heartbeats.Skip(1), (first, second) => (second - first).TotalSeconds);
        Assert.All(gaps, gap =>
            Assert.True(gap < LeaseSeconds, $"a heartbeat gap of {gap}s would trip the {LeaseSeconds}s lease"));
    }

    /// <summary>Delegates once, runs a read-only tool inside the specialist, then answers.</summary>
    private sealed class SlowDelegationModel(MutableClock clock, TimeSpan callDuration) : IAgentModel
    {
        private int _calls;

        public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
        {
            clock.Advance(callDuration);
            var text = Interlocked.Increment(ref _calls) switch
            {
                1 => """{"thought":"delegate","action":"delegate","agent":"runbook-researcher","task":"find the payments runbook"}""",
                2 => """{"thought":"search","action":"tool","tool":"search_runbooks","arguments":{"query":"payments 503"}}""",
                3 => """{"thought":"found","action":"answer","answer":"The runbook says restart the service."}""",
                _ => """{"thought":"done","action":"answer","answer":"Use the payments runbook."}"""
            };
            return Task.FromResult(new AgentModelResponse(text, "slow-model"));
        }
    }

    /// <summary>The in-memory store, with every accepted lease refresh timestamped on the test clock.</summary>
    private sealed class RecordingStore(MutableClock clock) : IAgentRunStore
    {
        private readonly InMemoryAgentRunStore _inner = new();
        private readonly List<DateTimeOffset> _heartbeats = [];

        public IReadOnlyList<DateTimeOffset> Heartbeats
        {
            get { lock (_heartbeats) return _heartbeats.ToArray(); }
        }

        public Task SaveRunAsync(AgentRun run, CancellationToken ct) => _inner.SaveRunAsync(run, ct);
        public Task<AgentRun?> GetRunAsync(Guid id, string tenantId, CancellationToken ct) =>
            _inner.GetRunAsync(id, tenantId, ct);
        public Task<AgentRunState?> GetRunStateAsync(Guid id, string tenantId, CancellationToken ct) =>
            _inner.GetRunStateAsync(id, tenantId, ct);
        public Task AppendStepAsync(AgentStep step, CancellationToken ct) => _inner.AppendStepAsync(step, ct);
        public Task<int> MaxStepSequenceAsync(Guid runId, CancellationToken ct) =>
            _inner.MaxStepSequenceAsync(runId, ct);
        public Task<bool> TryAppendStepAsync(AgentStep step, CancellationToken ct) =>
            _inner.TryAppendStepAsync(step, ct);
        public Task<IReadOnlyList<AgentStep>> ListStepsAsync(Guid runId, CancellationToken ct) =>
            _inner.ListStepsAsync(runId, ct);
        public Task<IReadOnlyList<AgentStep>> ListStepsAfterAsync(Guid runId, int afterSequence, CancellationToken ct) =>
            _inner.ListStepsAfterAsync(runId, afterSequence, ct);
        public Task<ActionRecord> EnsureActionAsync(ActionRecord action, CancellationToken ct) =>
            _inner.EnsureActionAsync(action, ct);
        public Task<ActionRecord?> GetLatestActionAsync(Guid approvalId, string tenantId, CancellationToken ct) =>
            _inner.GetLatestActionAsync(approvalId, tenantId, ct);
        public Task<IReadOnlyList<ActionRecord>> ListActionsAsync(Guid runId, CancellationToken ct) =>
            _inner.ListActionsAsync(runId, ct);
        public Task<ActionRecord?> TryClaimActionAsync(Guid actionId, string tenantId, string expectedPolicyFingerprint,
            DateTimeOffset now, CancellationToken ct) =>
            _inner.TryClaimActionAsync(actionId, tenantId, expectedPolicyFingerprint, now, ct);
        public Task<bool> TryCompleteActionAsync(Guid actionId, string tenantId, ActionExecutionState state,
            string resultSummary, ActionReconciliationEvidence? reconciliation, DateTimeOffset now, CancellationToken ct) =>
            _inner.TryCompleteActionAsync(actionId, tenantId, state, resultSummary, reconciliation, now, ct);
        public Task<bool> TryCloseUnstartedActionAsync(Guid actionId, string tenantId, string reason,
            DateTimeOffset now, CancellationToken ct) =>
            _inner.TryCloseUnstartedActionAsync(actionId, tenantId, reason, now, ct);
        public Task<IReadOnlyList<ActionRecord>> ListOrphanedDispatchedActionsAsync(int take, CancellationToken ct) =>
            _inner.ListOrphanedDispatchedActionsAsync(take, ct);
        public Task SaveApprovalAsync(ApprovalRequest request, CancellationToken ct) =>
            _inner.SaveApprovalAsync(request, ct);
        public Task<ApprovalRequest?> FindApprovalAsync(Guid runId, string toolName, string argumentsHash, CancellationToken ct) =>
            _inner.FindApprovalAsync(runId, toolName, argumentsHash, ct);
        public Task<ApprovalRequest?> GetLatestApprovalAsync(Guid runId, CancellationToken ct) =>
            _inner.GetLatestApprovalAsync(runId, ct);
        public Task<ApprovalRequest?> GetApprovalAsync(Guid approvalId, string tenantId, CancellationToken ct) =>
            _inner.GetApprovalAsync(approvalId, tenantId, ct);
        public Task<IReadOnlyList<AgentRun>> ListRunsAsync(
            string tenantId, AgentRunQuery query, CancellationToken ct) =>
            _inner.ListRunsAsync(tenantId, query, ct);
        public Task<int> CountRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) =>
            _inner.CountRunsAsync(tenantId, query, ct);
        public Task<IReadOnlyList<ApprovalRequest>> ListApprovalsAsync(Guid runId, CancellationToken ct) =>
            _inner.ListApprovalsAsync(runId, ct);
        public Task<IReadOnlyList<ApprovalRequest>> ListPendingApprovalsAsync(string tenantId, int take, CancellationToken ct) =>
            _inner.ListPendingApprovalsAsync(tenantId, take, ct);
        public Task<bool> TryDecideApprovalAsync(
            Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
            DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct) =>
            _inner.TryDecideApprovalAsync(approvalId, tenantId, decision, decidedBy, decidedAt, comment,
                policyFingerprint, ct);
        public Task<bool> TryRequeueForResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
            _inner.TryRequeueForResumeAsync(id, tenantId, now, ct);
        public Task<bool> TryResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
            _inner.TryResumeAsync(id, tenantId, now, ct);
        public Task<bool> TryUpdateProgressAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
            int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct) =>
            _inner.TryUpdateProgressAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct);
        public Task<bool> TryMarkWaitingAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
            int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct) =>
            _inner.TryMarkWaitingAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct);
        public Task<bool> TryCompleteAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
            int stepsUsed, string answer, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct) =>
            _inner.TryCompleteAsync(id, tenantId, expectedStatus, stepsUsed, answer, updatedAt, completedAt, ct);
        public Task<bool> TryFailAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
            int stepsUsed, string failureReason, DateTimeOffset updatedAt, DateTimeOffset completedAt,
            CancellationToken ct) =>
            _inner.TryFailAsync(id, tenantId, expectedStatus, stepsUsed, failureReason, updatedAt, completedAt, ct);
        public Task<AgentRun?> SetSharedGroupsAsync(
            Guid id, string tenantId, string createdBy, string[] groups, CancellationToken ct) =>
            _inner.SetSharedGroupsAsync(id, tenantId, createdBy, groups, ct);
        public Task<IReadOnlyList<AgentRun>> FailStaleRunningAsync(
            DateTimeOffset staleBefore, string failureReason, DateTimeOffset now, CancellationToken ct) =>
            _inner.FailStaleRunningAsync(staleBefore, failureReason, now, ct);

        public async Task<bool> TouchRunningAsync(Guid id, string tenantId, DateTimeOffset updatedAt, CancellationToken ct)
        {
            var touched = await _inner.TouchRunningAsync(id, tenantId, updatedAt, ct);
            if (touched)
            {
                lock (_heartbeats) _heartbeats.Add(clock.GetUtcNow());
            }
            return touched;
        }

        public Task<AgentRun?> CancelAsync(Guid id, string tenantId, string? createdBy, DateTimeOffset now, CancellationToken ct) =>
            _inner.CancelAsync(id, tenantId, createdBy, now, ct);
        public Task<int> PurgeFinishedAsync(DateTimeOffset olderThan, CancellationToken ct) =>
            _inner.PurgeFinishedAsync(olderThan, ct);
        public Task<IReadOnlyList<ApprovalRequest>> ExpireStaleApprovalsAsync(
            DateTimeOffset issuedBefore, DateTimeOffset now, int take, CancellationToken ct) =>
            _inner.ExpireStaleApprovalsAsync(issuedBefore, now, take, ct);
        public Task<AgentBacklog> GetBacklogAsync(DateTimeOffset now, CancellationToken ct) =>
            _inner.GetBacklogAsync(now, ct);
        public Task<AgentRun?> TryClaimQueuedAsync(DateTimeOffset now, CancellationToken ct) =>
            _inner.TryClaimQueuedAsync(now, ct);
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
