using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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

    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(),
        new HashSet<string> { "employee" }, false);

    private static AgentRunner CreateRunner(IAgentRunStore store, IAgentTool tool, ScriptedAgentModel model) =>
        new(store, new ToolRegistry([tool]), model,
            Options.Create(new AgentOptions
            {
                MaxSteps = 4, TimeoutSeconds = 30, MaxObservationChars = 2000,
                MaxGoalChars = 500, RunLeaseSeconds = 300
            }),
            TimeProvider.System, NullLogger<AgentRunner>.Instance);

    private static ScriptedAgentModel ScaleModel() => new(
        """{"thought":"scale","action":"tool","tool":"scale_deployment","arguments":{"service":"payments-api","replicas":"3"}}""",
        """{"thought":"done","action":"answer","answer":"Request accepted."}""");

    [Fact]
    public async Task DecisionRacingTheTransitionToWaitingIsRejectedInQueuedModeAndTheToolRunsOnce()
    {
        var inner = new InMemoryAgentRunStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ApprovalRequest? saved = null;
        var store = new HookedStore(inner, async (approval, _) =>
        {
            saved = approval;
            entered.TrySetResult();
            await release.Task;
        });
        var tool = new CountingApprovalTool();
        var model = ScaleModel();
        var runner = CreateRunner(store, tool, model);

        var startTask = runner.StartAsync(new StartAgentRun("scale payments-api to 3"), "alice", Scope, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var approval = Assert.IsType<ApprovalRequest>(saved);
        var running = await inner.GetRunAsync(approval.RunId, "tenant-a", default);
        Assert.Equal(AgentRunStatus.Running, running!.Status);

        // The approval exists but the run has not reached WaitingForApproval yet. A decision in this
        // window must be refused and must not leave an approved approval behind on a Running run.
        Assert.False(await inner.TryDecideApprovalAsync(approval.Id, "tenant-a", ApprovalDecision.Approved,
            "admin", DateTimeOffset.UtcNow, null, approval.PolicyFingerprint, default));
        Assert.Equal(ApprovalDecision.Pending, (await inner.GetApprovalAsync(approval.Id, "tenant-a", default))!.Decision);
        Assert.False(await inner.TryRequeueForResumeAsync(approval.RunId, "tenant-a", DateTimeOffset.UtcNow, default));
        Assert.False(await inner.TryResumeAsync(approval.RunId, "tenant-a", DateTimeOffset.UtcNow, default));
        Assert.Equal(0, tool.Calls);

        release.SetResult();
        var waiting = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        Assert.Equal(0, tool.Calls);

        // Once waiting, the same decision succeeds and the queued path executes the stored call once.
        Assert.True(await inner.TryDecideApprovalAsync(approval.Id, "tenant-a", ApprovalDecision.Approved,
            "admin", DateTimeOffset.UtcNow, null, approval.PolicyFingerprint, default));
        Assert.True(await inner.TryRequeueForResumeAsync(waiting.Id, "tenant-a", DateTimeOffset.UtcNow, default));
        var claimed = await inner.TryClaimQueuedAsync(DateTimeOffset.UtcNow, default);
        Assert.NotNull(claimed);
        var completed = await runner.ExecuteClaimedAsync(claimed!, default);

        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(1, tool.Calls);
        Assert.Equal(1, tool.MaxActive);
        var stored = Assert.Single(inner.Approvals, item => item.Id == approval.Id);
        Assert.Equal(ApprovalDecision.Approved, stored.Decision);
        Assert.NotNull(stored.ExecutedAt);
    }

    [Fact]
    public async Task DecisionAndInlineResumeRacingTheTransitionToWaitingCannotStartASecondDriver()
    {
        var inner = new InMemoryAgentRunStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ApprovalRequest? saved = null;
        var store = new HookedStore(inner, async (approval, _) =>
        {
            saved = approval;
            entered.TrySetResult();
            await release.Task;
        });
        var tool = new CountingApprovalTool();
        var model = ScaleModel();
        var runner = CreateRunner(store, tool, model);

        var startTask = runner.StartAsync(new StartAgentRun("scale payments-api to 3"), "alice", Scope, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var approval = Assert.IsType<ApprovalRequest>(saved);

        // While the original runner is still in the approval-creation window (Running), a decision
        // is refused and an inline resume returns without starting a second driver.
        Assert.False(await inner.TryDecideApprovalAsync(approval.Id, "tenant-a", ApprovalDecision.Approved,
            "admin", DateTimeOffset.UtcNow, null, approval.PolicyFingerprint, default));
        var raced = await runner.ResumeAsync(approval.RunId, "alice", Scope, default);
        Assert.Equal(AgentRunStatus.Running, raced.Status);
        Assert.Equal(0, tool.Calls);
        Assert.Single(model.Requests);

        release.SetResult();
        var waiting = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        Assert.Equal(0, tool.Calls);

        Assert.True(await inner.TryDecideApprovalAsync(approval.Id, "tenant-a", ApprovalDecision.Approved,
            "admin", DateTimeOffset.UtcNow, null, approval.PolicyFingerprint, default));
        var completed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(1, tool.Calls);
        Assert.Equal(1, tool.MaxActive);
        Assert.NotNull(Assert.Single(inner.Approvals, item => item.Id == approval.Id).ExecutedAt);
    }

    private sealed class CountingApprovalTool : IAgentTool
    {
        private int _active;
        private int _maxActive;
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public int MaxActive => Volatile.Read(ref _maxActive);

        public ToolDescriptor Descriptor { get; } = new(
            "scale_deployment", "Scale one deployment.",
            [
                new ToolParameter("service", "string", "Deployment name."),
                new ToolParameter("replicas", "string", "Desired replicas.")
            ],
            RequiresApproval: true);

        public async Task<ToolResult> InvokeAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            var active = Interlocked.Increment(ref _active);
            int observed;
            do { observed = Volatile.Read(ref _maxActive); }
            while (active > observed && Interlocked.CompareExchange(ref _maxActive, active, observed) != observed);
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            Interlocked.Decrement(ref _active);
            return ToolResult.Ok("scaled");
        }
    }

    /// <summary>Delegates to the in-memory store and pauses after an approval is saved.</summary>
    private sealed class HookedStore(
        InMemoryAgentRunStore inner, Func<ApprovalRequest, CancellationToken, Task> afterSaveApproval) : IAgentRunStore
    {
        public Task SaveRunAsync(AgentRun run, CancellationToken ct) => inner.SaveRunAsync(run, ct);
        public Task<AgentRun?> GetRunAsync(Guid id, string tenantId, CancellationToken ct) => inner.GetRunAsync(id, tenantId, ct);
        public Task<AgentRunState?> GetRunStateAsync(Guid id, string tenantId, CancellationToken ct) => inner.GetRunStateAsync(id, tenantId, ct);
        public Task AppendStepAsync(AgentStep step, CancellationToken ct) => inner.AppendStepAsync(step, ct);
        public Task<int> MaxStepSequenceAsync(Guid runId, CancellationToken ct) => inner.MaxStepSequenceAsync(runId, ct);
        public Task<bool> TryAppendStepAsync(AgentStep step, CancellationToken ct) => inner.TryAppendStepAsync(step, ct);
        public Task<IReadOnlyList<AgentStep>> ListStepsAsync(Guid runId, CancellationToken ct) => inner.ListStepsAsync(runId, ct);
        public Task<IReadOnlyList<AgentStep>> ListStepsAfterAsync(Guid runId, int afterSequence, CancellationToken ct) =>
            inner.ListStepsAfterAsync(runId, afterSequence, ct);
        public Task<ActionRecord> EnsureActionAsync(ActionRecord action, CancellationToken ct) =>
            inner.EnsureActionAsync(action, ct);
        public Task<ActionRecord?> GetLatestActionAsync(Guid approvalId, string tenantId, CancellationToken ct) =>
            inner.GetLatestActionAsync(approvalId, tenantId, ct);
        public Task<IReadOnlyList<ActionRecord>> ListActionsAsync(Guid runId, CancellationToken ct) =>
            inner.ListActionsAsync(runId, ct);
        public Task<ActionRecord?> TryClaimActionAsync(Guid actionId, string tenantId, string expectedPolicyFingerprint,
            DateTimeOffset now, CancellationToken ct) =>
            inner.TryClaimActionAsync(actionId, tenantId, expectedPolicyFingerprint, now, ct);
        public Task<bool> TryCompleteActionAsync(Guid actionId, string tenantId, ActionExecutionState state,
            string resultSummary, ActionReconciliationEvidence? reconciliation, DateTimeOffset now, CancellationToken ct) =>
            inner.TryCompleteActionAsync(actionId, tenantId, state, resultSummary, reconciliation, now, ct);
        public Task<bool> TryCloseUnstartedActionAsync(Guid actionId, string tenantId, string reason,
            DateTimeOffset now, CancellationToken ct) =>
            inner.TryCloseUnstartedActionAsync(actionId, tenantId, reason, now, ct);
        public Task<IReadOnlyList<ActionRecord>> ListOrphanedDispatchedActionsAsync(int take, CancellationToken ct) =>
            inner.ListOrphanedDispatchedActionsAsync(take, ct);
        public async Task SaveApprovalAsync(ApprovalRequest request, CancellationToken ct)
        {
            await inner.SaveApprovalAsync(request, ct);
            await afterSaveApproval(request, ct);
        }
        public Task<ApprovalRequest?> FindApprovalAsync(Guid runId, string toolName, string argumentsHash, CancellationToken ct) =>
            inner.FindApprovalAsync(runId, toolName, argumentsHash, ct);
        public Task<ApprovalRequest?> GetLatestApprovalAsync(Guid runId, CancellationToken ct) => inner.GetLatestApprovalAsync(runId, ct);
        public Task<IReadOnlyList<AgentRun>> ListRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) =>
            inner.ListRunsAsync(tenantId, query, ct);
        public Task<int> CountRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) => inner.CountRunsAsync(tenantId, query, ct);
        public Task<IReadOnlyList<ApprovalRequest>> ListApprovalsAsync(Guid runId, CancellationToken ct) => inner.ListApprovalsAsync(runId, ct);
        public Task<IReadOnlyList<ApprovalRequest>> ListPendingApprovalsAsync(string tenantId, int take, CancellationToken ct) =>
            inner.ListPendingApprovalsAsync(tenantId, take, ct);
        public Task<ApprovalRequest?> GetApprovalAsync(Guid approvalId, string tenantId, CancellationToken ct) =>
            inner.GetApprovalAsync(approvalId, tenantId, ct);
        public Task<bool> TryDecideApprovalAsync(Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
            DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct) =>
            inner.TryDecideApprovalAsync(approvalId, tenantId, decision, decidedBy, decidedAt, comment, policyFingerprint, ct);
        public Task<bool> TryRequeueForResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
            inner.TryRequeueForResumeAsync(id, tenantId, now, ct);
        public Task<bool> TryResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
            inner.TryResumeAsync(id, tenantId, now, ct);
        public Task<bool> TryUpdateProgressAsync(Guid id, string tenantId, AgentRunStatus expectedStatus, int stepsUsed,
            DateTimeOffset updatedAt, CancellationToken ct) =>
            inner.TryUpdateProgressAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct);
        public Task<bool> TryMarkWaitingAsync(Guid id, string tenantId, AgentRunStatus expectedStatus, int stepsUsed,
            DateTimeOffset updatedAt, CancellationToken ct) =>
            inner.TryMarkWaitingAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct);
        public Task<bool> TryCompleteAsync(Guid id, string tenantId, AgentRunStatus expectedStatus, int stepsUsed,
            string answer, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct) =>
            inner.TryCompleteAsync(id, tenantId, expectedStatus, stepsUsed, answer, updatedAt, completedAt, ct);
        public Task<bool> TryFailAsync(Guid id, string tenantId, AgentRunStatus expectedStatus, int stepsUsed,
            string failureReason, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct) =>
            inner.TryFailAsync(id, tenantId, expectedStatus, stepsUsed, failureReason, updatedAt, completedAt, ct);
        public Task<IReadOnlyList<AgentRun>> FailStaleRunningAsync(DateTimeOffset staleBefore, string failureReason,
            DateTimeOffset now, CancellationToken ct) => inner.FailStaleRunningAsync(staleBefore, failureReason, now, ct);
        public Task<bool> TouchRunningAsync(Guid id, string tenantId, DateTimeOffset updatedAt, CancellationToken ct) =>
            inner.TouchRunningAsync(id, tenantId, updatedAt, ct);
        public Task<AgentRun?> SetSharedGroupsAsync(Guid id, string tenantId, string createdBy, string[] groups, CancellationToken ct) =>
            inner.SetSharedGroupsAsync(id, tenantId, createdBy, groups, ct);
        public Task<AgentRun?> CancelAsync(Guid id, string tenantId, string? createdBy, DateTimeOffset now, CancellationToken ct) =>
            inner.CancelAsync(id, tenantId, createdBy, now, ct);
        public Task<int> PurgeFinishedAsync(DateTimeOffset olderThan, CancellationToken ct) => inner.PurgeFinishedAsync(olderThan, ct);
        public Task<IReadOnlyList<ApprovalRequest>> ExpireStaleApprovalsAsync(DateTimeOffset issuedBefore, DateTimeOffset now,
            int take, CancellationToken ct) => inner.ExpireStaleApprovalsAsync(issuedBefore, now, take, ct);
        public Task<AgentBacklog> GetBacklogAsync(DateTimeOffset now, CancellationToken ct) => inner.GetBacklogAsync(now, ct);
        public Task<AgentRun?> TryClaimQueuedAsync(DateTimeOffset now, CancellationToken ct) => inner.TryClaimQueuedAsync(now, ct);
    }
}
