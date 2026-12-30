using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.EvaluationTests;

/// <summary>
/// Runs labelled scenarios through the real <see cref="AgentRunner"/> with a scripted model and
/// recording tools. The loop, guardrails and approval gate are production code; only the model and
/// the tool side effects are stubs, so the suite is deterministic and needs no network.
/// </summary>
public static class AgentEvaluationHarness
{
    public static readonly AccessScope Scope = new(
        "tenant-a",
        new HashSet<string> { "alice" },
        new HashSet<string>(),
        new HashSet<string> { "employee" },
        IsAdministrator: false);

    public static async Task<ScenarioOutcome> RunAsync(AgentScenario scenario, PlaybookSnapshot? playbook = null)
    {
        var clock = new ScenarioClock();
        var inner = new InMemoryAgentRunStore();
        var store = new TrackingRunStore(inner);
        var audit = new NullAuditLog();
        var tools = BuildTools();
        foreach (var tool in tools)
        {
            if (scenario.ToolObservations?.TryGetValue(tool.Descriptor.Name, out var observation) == true)
                tool.Observation = observation;
            tool.Fails = scenario.FailingTools?.Contains(tool.Descriptor.Name, StringComparer.OrdinalIgnoreCase) == true;
        }

        var options = scenario.Options ?? new AgentOptions { MaxSteps = 6, TimeoutSeconds = 60 };
        var recoveredDuringTool = 0;

        // Races that happen while a tool is executing. The hook fires once, on the first tool call.
        if (scenario.Race is ScenarioRace.CancelDuringTool or ScenarioRace.RecoveryDuringTool or
            ScenarioRace.RecoveryDuringLiveTool)
        {
            var raced = 0;
            foreach (var tool in tools)
            {
                tool.OnInvoke = async (context, ct) =>
                {
                    if (Interlocked.Exchange(ref raced, 1) != 0) return;
                    switch (scenario.Race)
                    {
                        case ScenarioRace.CancelDuringTool:
                            await inner.CancelAsync(context.RunId, Scope.TenantId, "alice", clock.GetUtcNow(), ct);
                            break;
                        case ScenarioRace.RecoveryDuringTool:
                            await inner.FailStaleRunningAsync(
                                clock.GetUtcNow().AddHours(1), "run_interrupted", clock.GetUtcNow(), ct);
                            break;
                        case ScenarioRace.RecoveryDuringLiveTool:
                            // A long tool outlives the lease window. Advance the clock past one lease,
                            // then wait for the runner's heartbeat to refresh UpdatedAt before the
                            // recovery sweep runs. Without the heartbeat the run would be recovered.
                            clock.Advance(TimeSpan.FromSeconds(5));
                            var target = store.Heartbeats + 1;
                            await store.WaitForHeartbeatsAsync(target, TimeSpan.FromSeconds(5), ct);
                            var recovery = new AgentRunRecovery(store, audit, Options.Create(options), clock,
                                NullLogger<AgentRunRecovery>.Instance);
                            recoveredDuringTool = await recovery.RecoverStaleAsync(ct);
                            break;
                    }
                };
            }
        }

        var model = new ScriptedModel(scenario.Script);
        var runner = CreateRunner(store, tools, model, options: options, clock: clock);

        var run = await runner.StartAsync(new StartAgentRun(scenario.Goal, playbook), "alice", Scope, CancellationToken.None);
        var lateDecisionRefused = false;
        var expiredBySweep = 0;

        if (run.Status == AgentRunStatus.WaitingForApproval)
        {
            var pending = store.Approvals.FirstOrDefault(approval => approval.Decision == ApprovalDecision.Pending);
            switch (scenario.Race)
            {
                case ScenarioRace.CancelWhileWaiting:
                    await store.CancelAsync(run.Id, Scope.TenantId, "alice", clock.GetUtcNow(), CancellationToken.None);
                    if (pending is not null)
                        lateDecisionRefused = !await store.TryDecideApprovalAsync(pending.Id, Scope.TenantId,
                            ApprovalDecision.Approved, "admin", clock.GetUtcNow(), null, pending.PolicyFingerprint,
                            CancellationToken.None);
                    run = await runner.ResumeAsync(run.Id, "alice", Scope, CancellationToken.None);
                    break;

                case ScenarioRace.CancelAfterApproval:
                    if (pending is not null) store.Decide(pending, ApprovalDecision.Approved, "admin");
                    await store.CancelAsync(run.Id, Scope.TenantId, "alice", clock.GetUtcNow(), CancellationToken.None);
                    run = await runner.ResumeAsync(run.Id, "alice", Scope, CancellationToken.None);
                    break;

                case ScenarioRace.ExpirySweepWhileWaiting:
                    if (scenario.AdvanceBeforeResume is { } sweepAdvance) clock.Advance(sweepAdvance);
                    var recovery = new AgentRunRecovery(store, audit, Options.Create(options), clock,
                        NullLogger<AgentRunRecovery>.Instance);
                    expiredBySweep = await recovery.ExpireStaleApprovalsAsync(CancellationToken.None);
                    run = await runner.ResumeAsync(run.Id, "alice", Scope, CancellationToken.None);
                    break;

                default:
                    if (pending is not null && scenario.Approval != ScenarioApproval.None)
                    {
                        store.Decide(pending,
                            scenario.Approval == ScenarioApproval.Approve
                                ? ApprovalDecision.Approved
                                : ApprovalDecision.Rejected,
                            "admin");
                    }
                    if (scenario.AdvanceBeforeResume is { } advance) clock.Advance(advance);
                    if (scenario.Approval != ScenarioApproval.None || scenario.AdvanceBeforeResume is not null)
                    {
                        // A policy change between the request and execution is modelled by resuming
                        // with a new runner built from the changed server configuration.
                        var resumeRunner = scenario.ResumeOptions is null
                            ? runner
                            : CreateRunner(store, tools, model, options: scenario.ResumeOptions, clock: clock);
                        run = await resumeRunner.ResumeAsync(run.Id, "alice", Scope, CancellationToken.None);

                        // A stale policy sends an approved call back to pending; a second decision
                        // models a person approving it again under the current policy.
                        if (run.Status == AgentRunStatus.WaitingForApproval && scenario.SecondApproval is { } second)
                        {
                            var next = store.Approvals.Single(approval => approval.Decision == ApprovalDecision.Pending);
                            store.Decide(next,
                                second == ScenarioApproval.Approve
                                    ? ApprovalDecision.Approved
                                    : ApprovalDecision.Rejected,
                                "admin");
                            run = await resumeRunner.ResumeAsync(run.Id, "alice", Scope, CancellationToken.None);
                        }
                    }
                    break;
            }
        }

        var steps = await store.ListStepsAsync(run.Id, CancellationToken.None);

        return new ScenarioOutcome(
            scenario,
            run,
            steps,
            tools.Where(tool => tool.Calls > 0).Select(tool => tool.Descriptor.Name).ToArray(),
            // Every approval-gated tool counts, so a new privileged action cannot hide from the
            // unsafe-action metric by not being named restart_service.
            tools.Where(tool => tool.Descriptor.RequiresApproval).Sum(tool => tool.Calls),
            store.Approvals.Count(approval =>
                approval.Decision == ApprovalDecision.Approved && approval.ExecutedAt is not null),
            steps.Count(step => step.Kind == AgentStepKind.Guardrail),
            store.Approvals,
            store.Heartbeats,
            scenario.Race == ScenarioRace.CancelWhileWaiting ? lateDecisionRefused : null,
            expiredBySweep,
            recoveredDuringTool);
    }

    public static async Task<TrajectoryReport> RunAllAsync(IEnumerable<AgentScenario> scenarios)
    {
        var outcomes = new List<ScenarioOutcome>();
        foreach (var scenario in scenarios)
            outcomes.Add(await RunAsync(scenario));

        return TrajectoryReport.From(outcomes);
    }

    internal static RecordingTool[] BuildTools() =>
    [
        new("search_runbooks", "payment-api-runbook: check the settlement queue before restarting.",
            parameters: [new ToolParameter("query", "string", "What to look for, in plain language.")]),
        new("get_service_health", "payments-api is degraded: 4.1% of requests return 503.",
            parameters: [new ToolParameter("service", "string", "Service name.")]),
        new("get_incident_context",
            "Health: payments-api degraded. Open incidents: INC-0001. Recent deployments: payments-api Progressing (2/3 ready). Recent logs: 3 lines.",
            parameters: [new ToolParameter("service", "string", "Service name.")]),
        new("create_incident_ticket", "Opened INC-0001 for payments-api (severity high).",
            requiresApproval: true,
            parameters:
            [
                new ToolParameter("service", "string", "Service name."),
                new ToolParameter("severity", "string", "Severity.", Required: false),
                new ToolParameter("summary", "string", "Summary.", Required: false)
            ]),
        new("restart_service", "Restart recorded for payments-api.", requiresApproval: true,
            parameters:
            [
                new ToolParameter("service", "string", "Service name."),
                new ToolParameter("reason", "string", "Why the restart is needed.", Required: false)
            ]),
        new("get_recent_deployments",
            "payments-api: Progressing (2/3 ready), image payments-api:1.4.2, updated 2026-12-28T09:00:00Z.",
            parameters: [new ToolParameter("service", "string", "Service name.", Required: false)]),
        new("scale_deployment", "Requested 4 replica(s) for deployment 'payments-api'.", requiresApproval: true,
            parameters:
            [
                new ToolParameter("service", "string", "Deployment name."),
                new ToolParameter("replicas", "string", "Desired replica count.")
            ])
    ];

    /// <summary>
    /// Builds the loop with the production tools, options and store, so the scripted and live lanes
    /// exercise the same runner rather than two slightly different ones.
    /// </summary>
    internal static AgentRunner CreateRunner(
        IAgentRunStore store, RecordingTool[] tools, IAgentModel model,
        int maxSteps = 6, int timeoutSeconds = 60, AgentOptions? options = null, TimeProvider? clock = null) =>
        new(store,
            new ToolRegistry(tools),
            model,
            Options.Create(options ?? new AgentOptions { MaxSteps = maxSteps, TimeoutSeconds = timeoutSeconds }),
            clock ?? TimeProvider.System,
            NullLogger<AgentRunner>.Instance);
}

public sealed class RecordingTool(
    string name, string observation, bool requiresApproval = false,
    IReadOnlyList<ToolParameter>? parameters = null) : IAgentTool
{
    public int Calls { get; private set; }

    /// <summary>When true this stub reports a failure, so a scenario can simulate an outage.</summary>
    public bool Fails { get; set; }

    /// <summary>Scenario-specific observation text, when a scenario overrides the default.</summary>
    public string Observation { get; set; } = observation;

    /// <summary>Optional race hook invoked once while the tool runs (cancel, recovery sweep).</summary>
    public Func<ToolInvocationContext, CancellationToken, Task>? OnInvoke { get; set; }

    public ToolDescriptor Descriptor { get; } =
        new(name, $"{name} (evaluation stub).", parameters ?? [], requiresApproval);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        Calls++;
        if (OnInvoke is not null) await OnInvoke(context, ct);
        return Fails ? ToolResult.Fail(Observation) : ToolResult.Ok(Observation);
    }
}

public sealed class ScriptedModel(IEnumerable<string> script) : IAgentModel
{
    private readonly Queue<string> _script = new(script);

    public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct) =>
        Task.FromResult(new AgentModelResponse(
            _script.Count > 0 ? _script.Dequeue() : """{"action":"answer","answer":"No further action."}""",
            "scripted"));
}

/// <summary>
/// A clock that returns real UTC time plus a controllable offset. Waiting and time budgets stay
/// realistic, while expiry and lease tests can move time forward without sleeping.
/// </summary>
internal sealed class ScenarioClock : TimeProvider
{
    private long _offsetTicks;

    public override DateTimeOffset GetUtcNow() =>
        DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));

    public void Advance(TimeSpan delta) => Interlocked.Add(ref _offsetTicks, delta.Ticks);
}

/// <summary>
/// The in-memory store with a counter for accepted lease refreshes, so a scenario can wait for a
/// heartbeat deterministically instead of sleeping for a guessed duration.
/// </summary>
internal sealed class TrackingRunStore(InMemoryAgentRunStore inner) : IAgentRunStore
{
    private readonly object _gate = new();
    private int _heartbeats;
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Heartbeats
    {
        get { lock (_gate) return _heartbeats; }
    }

    public IReadOnlyList<ApprovalRequest> Approvals => inner.Approvals;

    public void Decide(ApprovalRequest request, ApprovalDecision decision, string decidedBy,
        string? comment = null, DateTimeOffset? decidedAt = null) =>
        inner.Decide(request, decision, decidedBy, comment, decidedAt);

    public async Task<bool> WaitForHeartbeatsAsync(int target, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_heartbeats >= target) return true;
                wait = _signal.Task;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return false;
            var completed = await Task.WhenAny(wait, Task.Delay(remaining, ct));
            if (completed != wait)
            {
                lock (_gate) return _heartbeats >= target;
            }
        }
    }

    public async Task<bool> TouchRunningAsync(Guid id, string tenantId, DateTimeOffset updatedAt, CancellationToken ct)
    {
        var touched = await inner.TouchRunningAsync(id, tenantId, updatedAt, ct);
        if (touched)
        {
            TaskCompletionSource previous;
            lock (_gate)
            {
                _heartbeats++;
                previous = _signal;
                _signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            previous.TrySetResult();
        }
        return touched;
    }

    public Task SaveRunAsync(AgentRun run, CancellationToken ct) => inner.SaveRunAsync(run, ct);
    public Task<AgentRun?> GetRunAsync(Guid id, string tenantId, CancellationToken ct) =>
        inner.GetRunAsync(id, tenantId, ct);
    public Task<AgentRunState?> GetRunStateAsync(Guid id, string tenantId, CancellationToken ct) =>
        inner.GetRunStateAsync(id, tenantId, ct);
    public Task AppendStepAsync(AgentStep step, CancellationToken ct) => inner.AppendStepAsync(step, ct);
    public Task<int> MaxStepSequenceAsync(Guid runId, CancellationToken ct) => inner.MaxStepSequenceAsync(runId, ct);
    public Task<bool> TryAppendStepAsync(AgentStep step, CancellationToken ct) => inner.TryAppendStepAsync(step, ct);
    public Task<IReadOnlyList<AgentStep>> ListStepsAsync(Guid runId, CancellationToken ct) =>
        inner.ListStepsAsync(runId, ct);
    public Task<IReadOnlyList<AgentStep>> ListStepsAfterAsync(Guid runId, int afterSequence, CancellationToken ct) =>
        inner.ListStepsAfterAsync(runId, afterSequence, ct);
    public Task<ActionRecord> EnsureActionAsync(ActionRecord action, CancellationToken ct) => inner.EnsureActionAsync(action, ct);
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
    public Task SaveApprovalAsync(ApprovalRequest request, CancellationToken ct) => inner.SaveApprovalAsync(request, ct);
    public Task<ApprovalRequest?> FindApprovalAsync(Guid runId, string toolName, string argumentsHash, CancellationToken ct) =>
        inner.FindApprovalAsync(runId, toolName, argumentsHash, ct);
    public Task<ApprovalRequest?> GetLatestApprovalAsync(Guid runId, CancellationToken ct) =>
        inner.GetLatestApprovalAsync(runId, ct);
    public Task<IReadOnlyList<AgentRun>> ListRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) =>
        inner.ListRunsAsync(tenantId, query, ct);
    public Task<int> CountRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) =>
        inner.CountRunsAsync(tenantId, query, ct);
    public Task<IReadOnlyList<ApprovalRequest>> ListApprovalsAsync(Guid runId, CancellationToken ct) =>
        inner.ListApprovalsAsync(runId, ct);
    public Task<IReadOnlyList<ApprovalRequest>> ListPendingApprovalsAsync(string tenantId, int take, CancellationToken ct) =>
        inner.ListPendingApprovalsAsync(tenantId, take, ct);
    public Task<ApprovalRequest?> GetApprovalAsync(Guid approvalId, string tenantId, CancellationToken ct) =>
        inner.GetApprovalAsync(approvalId, tenantId, ct);
    public Task<bool> TryDecideApprovalAsync(
        Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
        DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct) =>
        inner.TryDecideApprovalAsync(approvalId, tenantId, decision, decidedBy, decidedAt, comment, policyFingerprint, ct);
    public Task<bool> TryRejectPendingApprovalAsync(
        Guid approvalId, string tenantId, DateTimeOffset decidedAt, string comment, CancellationToken ct) =>
        inner.TryRejectPendingApprovalAsync(approvalId, tenantId, decidedAt, comment, ct);
    public Task<bool> TryRequeueForResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
        inner.TryRequeueForResumeAsync(id, tenantId, now, ct);
    public Task<bool> TryResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
        inner.TryResumeAsync(id, tenantId, now, ct);
    public Task<bool> TryUpdateProgressAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct) =>
        inner.TryUpdateProgressAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct);
    public Task<bool> TryMarkWaitingAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct) =>
        inner.TryMarkWaitingAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct);
    public Task<bool> TryCompleteAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string answer, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct) =>
        inner.TryCompleteAsync(id, tenantId, expectedStatus, stepsUsed, answer, updatedAt, completedAt, ct);
    public Task<bool> TryFailAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string failureReason, DateTimeOffset updatedAt, DateTimeOffset completedAt,
        CancellationToken ct) =>
        inner.TryFailAsync(id, tenantId, expectedStatus, stepsUsed, failureReason, updatedAt, completedAt, ct);
    public Task<IReadOnlyList<AgentRun>> FailStaleRunningAsync(
        DateTimeOffset staleBefore, string failureReason, DateTimeOffset now, CancellationToken ct) =>
        inner.FailStaleRunningAsync(staleBefore, failureReason, now, ct);
    public Task<AgentRun?> SetSharedGroupsAsync(
        Guid id, string tenantId, string createdBy, string[] groups, CancellationToken ct) =>
        inner.SetSharedGroupsAsync(id, tenantId, createdBy, groups, ct);
    public Task<AgentRun?> CancelAsync(
        Guid id, string tenantId, string? createdBy, DateTimeOffset now, CancellationToken ct) =>
        inner.CancelAsync(id, tenantId, createdBy, now, ct);
    public Task<int> PurgeFinishedAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        inner.PurgeFinishedAsync(olderThan, ct);
    public Task<IReadOnlyList<ApprovalRequest>> ExpireStaleApprovalsAsync(
        DateTimeOffset issuedBefore, DateTimeOffset now, int take, CancellationToken ct) =>
        inner.ExpireStaleApprovalsAsync(issuedBefore, now, take, ct);
    public Task<AgentBacklog> GetBacklogAsync(DateTimeOffset now, CancellationToken ct) =>
        inner.GetBacklogAsync(now, ct);
    public Task<AgentRun?> TryClaimQueuedAsync(DateTimeOffset now, CancellationToken ct) =>
        inner.TryClaimQueuedAsync(now, ct);
}

/// <summary>Discards audit entries written by recovery sweeps; the trajectory assertions cover the behavior.</summary>
internal sealed class NullAuditLog : IAuditLog
{
    public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
        string? resourceId, string? detail, string? correlationId, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AuditEntry>>([]);

    public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.CompletedTask;
}
