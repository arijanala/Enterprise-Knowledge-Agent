using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// Deterministic tests for uncertain outcomes after a privileged action. No Docker, Kubernetes or
/// hosted model is needed: tools and reconcilers are in-memory fakes and time is fixed.
/// </summary>
public sealed class ActionOutcomeTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AppliedChangeWithDroppedResponseReconcilesReadOnlyAndNeverWritesTwice()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AmbiguousScaleTool(Now) { ApplyOnWrite = true, DesiredReplicas = 2, ReadyReplicas = 2 };
        var model = new ScriptedAgentModel(ScaleCall(3), Answer("This answer must never be reached."));
        var runner = CreateRunner(store, model, tool);

        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        var failed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal("action_outcome_unknown", failed.FailureReason);
        Assert.Equal(1, tool.Writes);
        Assert.Equal(1, tool.Reconciliations);
        Assert.Single(model.Requests); // the run stopped before asking the model again
        Assert.Equal(3, tool.DesiredReplicas);
        Assert.Equal(2, tool.ReadyReplicas); // ready state is still distinct from desired state

        var consumed = Assert.Single(store.Approvals);
        Assert.NotNull(consumed.ExecutedAt);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.OutcomeUnknown, action.State);
        Assert.NotNull(action.DispatchStartedAt);
        Assert.NotNull(action.CompletedAt);
        Assert.NotNull(action.Reconciliation);
        Assert.True(action.Reconciliation!.StateObserved);
        Assert.True(action.Reconciliation.RequestedStateObserved);
        Assert.Equal(3, action.Reconciliation.DesiredReplicas);
        Assert.Equal(2, action.Reconciliation.ReadyReplicas);

        var steps = await store.ListStepsAsync(waiting.Id, default);
        var call = Assert.Single(steps, step => step.Kind == AgentStepKind.ToolCall);
        Assert.Contains("dispatch started", call.Summary);
        Assert.Contains(action.OperationId, call.Summary);
        var outcome = Assert.Single(steps, step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("Outcome unknown", outcome.Summary);
        Assert.Contains("approved by 'admin'", outcome.Summary);
        Assert.Contains("approval was consumed", outcome.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no automatic retry", outcome.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Reconciliation observed target state after the ambiguous result", outcome.Summary);
        Assert.Contains("does not confirm", outcome.Summary);
        Assert.Contains("requested desired state observed: yes", outcome.Summary);
        Assert.Contains("Observed desired replicas: 3", outcome.Summary);
        Assert.Contains("ready replicas: 2", outcome.Summary);
        Assert.Contains("ready state is separate", outcome.Summary);

        // A later resume of the same failed run cannot dispatch again.
        var again = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);
        Assert.Equal(AgentRunStatus.Failed, again.Status);
        Assert.Equal(1, tool.Writes);
        Assert.Equal(1, tool.Reconciliations);
    }

    [Fact]
    public async Task TimeoutWhereTargetDidNotChangeStaysUnknownAndRequiresAHumanDecision()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AmbiguousScaleTool(Now)
        {
            ApplyOnWrite = false,
            DesiredReplicas = 2,
            ReadyReplicas = 2,
            Message = "The tool timed out after dispatch; the outcome is unknown."
        };
        var model = new ScriptedAgentModel(ScaleCall(3), Answer("Must not run."));
        var runner = CreateRunner(store, model, tool);

        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        var failed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal("action_outcome_unknown", failed.FailureReason);
        Assert.Equal(1, tool.Writes);
        Assert.Equal(1, tool.Reconciliations);
        Assert.Single(model.Requests);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.OutcomeUnknown, action.State);
        Assert.NotNull(action.Reconciliation);
        Assert.True(action.Reconciliation!.StateObserved);
        Assert.False(action.Reconciliation.RequestedStateObserved);
        Assert.Equal(2, action.Reconciliation.DesiredReplicas);
        var outcome = Assert.Single(await store.ListStepsAsync(waiting.Id, default),
            step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("requested desired state observed: no", outcome.Summary);
        Assert.Contains("operator or human decision is required", outcome.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no automatic retry", outcome.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(Assert.Single(store.Approvals).ExecutedAt);
    }

    [Fact]
    public async Task UnknownOutcomeWithUnavailableReconciliationPreservesUnknownState()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AmbiguousScaleTool(Now) { ReconcileObserves = false };
        var model = new ScriptedAgentModel(ScaleCall(3), Answer("Must not run."));
        var runner = CreateRunner(store, model, tool);

        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        var failed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal("action_outcome_unknown", failed.FailureReason);
        Assert.Equal(1, tool.Writes);
        Assert.Equal(1, tool.Reconciliations);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.OutcomeUnknown, action.State);
        Assert.NotNull(action.Reconciliation);
        Assert.False(action.Reconciliation!.StateObserved);
        Assert.Null(action.Reconciliation.RequestedStateObserved);
        var outcome = Assert.Single(await store.ListStepsAsync(waiting.Id, default),
            step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("target state could not be determined", outcome.Summary);
        Assert.Contains("outcome remains unknown", outcome.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("operator or human decision is required", outcome.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessCrashAfterDispatchRecoversAsUnknownAndOnlyReconciles()
    {
        var store = new InMemoryAgentRunStore();
        var runId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        var actionId = Guid.NewGuid();
        const string fingerprint = "policy-fingerprint-test";
        const string arguments = """{"replicas":"3","service":"payments-api"}""";
        var stale = new AgentRun(runId, "tenant-a", "alice", "scale payments-api to 3 replicas",
            AgentRunStatus.Running, StepsUsed: 2, MaxSteps: 8, CreatedAt: Now.AddMinutes(-30),
            UpdatedAt: Now.AddMinutes(-10), ScopeUserIds: ["alice"]);
        await store.SaveRunAsync(stale, default);
        await store.SaveRunAsync(stale with { Status = AgentRunStatus.WaitingForApproval }, default);
        await store.SaveApprovalAsync(new ApprovalRequest(approvalId, runId, "tenant-a",
            "scale_deployment", "test-action-hash", arguments, "alice",
            ApprovalDecision.Pending, Now.AddMinutes(-12)), default);
        Assert.True(await store.TryDecideApprovalAsync(approvalId, "tenant-a", ApprovalDecision.Approved,
            "admin", Now.AddMinutes(-11), "checked", fingerprint, default));
        await store.SaveRunAsync(stale, default);
        await store.EnsureActionAsync(new ActionRecord(actionId, runId, "tenant-a", approvalId,
            "scale_deployment", arguments, "test-action-hash", fingerprint,
            ActionExecutionState.ApprovedNotStarted, Now.AddMinutes(-11),
            UpdatedAt: Now.AddMinutes(-11)), default);

        // Simulate the write being dispatched before the process died: the action is claimed, the
        // approval is consumed and the target state changed, but no result was persisted.
        var claimed = await store.TryClaimActionAsync(actionId, "tenant-a", fingerprint, Now.AddMinutes(-10), default);
        Assert.NotNull(claimed);
        Assert.Equal(ActionExecutionState.DispatchStarted, claimed!.State);

        var tool = new AmbiguousScaleTool(Now) { DesiredReplicas = 3, ReadyReplicas = 2 };
        var audit = new RecordingAudit();
        var recovery = new AgentRunRecovery(store, audit, Options.Create(new AgentOptions { RunLeaseSeconds = 300 }),
            new FixedTimeProvider(Now), NullLogger<AgentRunRecovery>.Instance,
            new ToolRegistry([tool]));

        var recovered = await recovery.RecoverStaleAsync(default);

        Assert.Equal(1, recovered);
        Assert.Equal(0, tool.Writes); // recovery never invoked the write tool
        Assert.Equal(1, tool.Reconciliations);
        var failed = await store.GetRunAsync(runId, "tenant-a", default);
        Assert.Equal(AgentRunStatus.Failed, failed!.Status);
        Assert.Equal(AgentRunRecovery.InterruptedFailureReason, failed.FailureReason);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.OutcomeUnknown, action.State);
        Assert.True(action.Reconciliation!.RequestedStateObserved);
        Assert.Equal(3, action.Reconciliation.DesiredReplicas);
        Assert.Equal(2, action.Reconciliation.ReadyReplicas);
        var outcome = Assert.Single(await store.ListStepsAsync(runId, default),
            step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("Outcome unknown", outcome.Summary);
        Assert.Contains("Recovery did not resend the write", outcome.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Reconciliation observed target state", outcome.Summary);
        Assert.Contains("does not confirm", outcome.Summary);
        Assert.Contains(audit.Entries, entry => entry.Action == "agent.action.recovered");

        // Another sweep cannot reconcile or dispatch it again once concluded.
        Assert.Equal(0, await recovery.RecoverStaleAsync(default));
        Assert.Equal(0, tool.Writes);
        Assert.Equal(1, tool.Reconciliations);
    }

    [Fact]
    public async Task ConfirmedSuccessRecordsApprovalDispatchAndResultLifecycle()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("scale_deployment", requiresApproval: true,
            invoke: _ => ToolResult.Ok("The Kubernetes API accepted the scale request for 3 replica(s)."),
            parameters:
            [
                new ToolParameter("service", "string", "service"),
                new ToolParameter("replicas", "string", "replicas")
            ]);
        var model = new ScriptedAgentModel(ScaleCall(3), Answer("Scale accepted."));
        var runner = CreateRunner(store, model, tool);

        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");
        var completed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(2, model.Requests.Count);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.ConfirmedSuccess, action.State);
        Assert.NotNull(action.DispatchStartedAt);
        Assert.NotNull(action.CompletedAt);
        var call = Assert.Single(await store.ListStepsAsync(waiting.Id, default),
            step => step.Kind == AgentStepKind.ToolCall);
        Assert.Contains("Approval", call.Summary);
        Assert.Contains("dispatch started", call.Summary);
        Assert.Contains(action.OperationId, call.Summary);
        var outcome = Assert.Single(await store.ListStepsAsync(waiting.Id, default),
            step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("approved by 'admin'", outcome.Summary);
        Assert.Contains("executed once", outcome.Summary);
        Assert.Contains("Integration result: succeeded", outcome.Summary);
        Assert.Contains("accepted the scale request", outcome.Summary);
        Assert.NotNull(Assert.Single(store.Approvals).ExecutedAt);
    }

    [Fact]
    public async Task KnownRejectionIsRecordedAsKnownFailureAndTheRunCanContinue()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("scale_deployment", requiresApproval: true,
            invoke: _ => ToolResult.Fail("The Kubernetes API returned 409; the request was rejected."),
            parameters:
            [
                new ToolParameter("service", "string", "service"),
                new ToolParameter("replicas", "string", "replicas")
            ]);
        var model = new ScriptedAgentModel(ScaleCall(3), Answer("The scale was rejected."));
        var runner = CreateRunner(store, model, tool);

        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");
        var completed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(2, model.Requests.Count);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.KnownFailure, action.State);
        Assert.Equal("The Kubernetes API returned 409; the request was rejected.", action.ResultSummary);
        var outcome = Assert.Single(await store.ListStepsAsync(waiting.Id, default),
            step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("Integration result: failed (known failure)", outcome.Summary);
        Assert.Contains("No automatic retry", outcome.Summary);
        Assert.DoesNotContain("Outcome unknown", outcome.Summary);
        Assert.NotNull(Assert.Single(store.Approvals).ExecutedAt);
    }

    [Fact]
    public async Task ConcurrentStoreClaimsAllowOnlyOneWinnerAndKeepTheClaimedState()
    {
        var store = new InMemoryAgentRunStore();
        var runId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        var actionId = Guid.NewGuid();
        const string fingerprint = "fp-concurrent";
        await store.SaveRunAsync(new AgentRun(runId, "tenant-a", "alice", "scale payments-api",
            AgentRunStatus.WaitingForApproval, 1, 8, Now, Now), default);
        await store.SaveApprovalAsync(new ApprovalRequest(approvalId, runId, "tenant-a",
            "scale_deployment", "hash", "{}", "alice", ApprovalDecision.Pending, Now), default);
        Assert.True(await store.TryDecideApprovalAsync(approvalId, "tenant-a", ApprovalDecision.Approved,
            "admin", Now, null, fingerprint, default));
        var intent = await store.EnsureActionAsync(new ActionRecord(actionId, runId, "tenant-a", approvalId,
            "scale_deployment", "{}", "hash", fingerprint, ActionExecutionState.ApprovedNotStarted, Now), default);

        var attempts = Enumerable.Range(0, 16)
            .Select(_ => store.TryClaimActionAsync(intent.Id, "tenant-a", fingerprint, Now.AddSeconds(1), default))
            .ToArray();
        var claims = await Task.WhenAll(attempts);

        Assert.Equal(1, claims.Count(claim => claim is not null));
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.DispatchStarted, action.State);
        Assert.True(await store.TryCompleteActionAsync(intent.Id, "tenant-a",
            ActionExecutionState.OutcomeUnknown, "dropped response", null, Now.AddSeconds(2), default));

        // Re-ensuring an intent for the same approval/fingerprint returns the claimed record and
        // never resets it to ApprovedNotStarted. A late claim loses.
        var ensured = await store.EnsureActionAsync(new ActionRecord(Guid.NewGuid(), runId, "tenant-a",
            approvalId, "scale_deployment", "{}", "hash", fingerprint,
            ActionExecutionState.ApprovedNotStarted, Now.AddSeconds(3)), default);
        Assert.Equal(intent.Id, ensured.Id);
        Assert.Equal(ActionExecutionState.OutcomeUnknown, ensured.State);
        Assert.Null(await store.TryClaimActionAsync(intent.Id, "tenant-a", fingerprint, Now.AddSeconds(4), default));
    }

    [Fact]
    public async Task AClaimedActionCannotBeResetToNotStarted()
    {
        var store = new InMemoryAgentRunStore();
        var runId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        const string fingerprint = "fp-reset";
        await store.SaveRunAsync(new AgentRun(runId, "tenant-a", "alice", "scale payments-api",
            AgentRunStatus.WaitingForApproval, 1, 8, Now, Now), default);
        await store.SaveApprovalAsync(new ApprovalRequest(approvalId, runId, "tenant-a",
            "scale_deployment", "hash", "{}", "alice", ApprovalDecision.Pending, Now), default);
        await store.TryDecideApprovalAsync(approvalId, "tenant-a", ApprovalDecision.Approved,
            "admin", Now, null, fingerprint, default);
        var intent = await store.EnsureActionAsync(new ActionRecord(Guid.NewGuid(), runId, "tenant-a",
            approvalId, "scale_deployment", "{}", "hash", fingerprint,
            ActionExecutionState.ApprovedNotStarted, Now), default);
        Assert.NotNull(await store.TryClaimActionAsync(intent.Id, "tenant-a", fingerprint, Now, default));

        Assert.False(await store.TryCloseUnstartedActionAsync(intent.Id, "tenant-a", "should not close", Now, default));
        var stored = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.DispatchStarted, stored.State);
        Assert.Null(stored.CompletedAt);
    }

    [Fact]
    public async Task ConcurrentResumesOfAnApprovedRunDispatchOnlyOnce()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AmbiguousScaleTool(Now) { DesiredReplicas = 3, ReadyReplicas = 3 };
        var model = new ScriptedAgentModel(ScaleCall(3), Answer("First."), Answer("Second."));
        var runner = CreateRunner(store, model, tool);
        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        var resumes = await Task.WhenAll(
            runner.ResumeAsync(waiting.Id, "alice", Scope, default),
            runner.ResumeAsync(waiting.Id, "alice", Scope, default));

        // The winning driver fails the run on the unknown outcome; the losing driver either sees
        // the winner's failed state or returns the already-running row without starting a driver.
        Assert.Contains(resumes, run =>
            run.Status == AgentRunStatus.Failed && run.FailureReason == "action_outcome_unknown");
        Assert.All(resumes, run => Assert.True(run.Status is AgentRunStatus.Failed or AgentRunStatus.Running));
        Assert.Equal(1, tool.Writes);
        Assert.Equal(1, tool.Reconciliations);
        Assert.Equal(1, Assert.Single(store.Actions).Reconciliation is not null ? 1 : 0);
        Assert.Single(await store.ListStepsAsync(waiting.Id, default),
            step => step.Kind == AgentStepKind.ActionOutcome);
    }

    [Fact]
    public async Task CancellationAfterDispatchMarksUnknownAndDoesNotRedispatch()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new BlockingPrivilegedTool(Now);
        var model = new ScriptedAgentModel(ScaleCall(3), Answer("Must not run."));
        var runner = CreateRunner(store, model, tool);
        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        using var cancellation = new CancellationTokenSource();
        var resume = runner.ResumeAsync(waiting.Id, "alice", Scope, cancellation.Token);
        await tool.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resume);

        Assert.Equal(1, tool.Writes);
        Assert.Equal(1, tool.Reconciliations);
        Assert.NotNull(Assert.Single(store.Approvals).ExecutedAt);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.OutcomeUnknown, action.State);
        Assert.NotNull(action.Reconciliation);
        var outcome = Assert.Single(await store.ListStepsAsync(waiting.Id, default),
            step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("Outcome unknown", outcome.Summary);
        Assert.Contains("cancelled after dispatch started", outcome.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no automatic retry", outcome.Summary, StringComparison.OrdinalIgnoreCase);

        // The consumed approval cannot be used for a second write, even if the run is resumed again.
        await runner.ResumeAsync(waiting.Id, "alice", Scope, default);
        Assert.Equal(1, tool.Writes);
    }

    [Fact]
    public async Task PolicyChangeBeforeDispatchClosesUnstartedActionAndSendsNoWrite()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AmbiguousScaleTool(Now);
        var model = new ScriptedAgentModel(ScaleCall(3));
        var first = CreateRunner(store, model, tool, allowedTools: ["scale_deployment"]);
        var waiting = await first.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        // The allow-list changed after approval, so the policy fingerprint no longer matches.
        var changed = CreateRunner(store, model, tool, allowedTools: ["search_runbooks", "scale_deployment"]);
        var resumed = await changed.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.WaitingForApproval, resumed.Status);
        Assert.Equal(0, tool.Writes);
        Assert.Equal(0, tool.Reconciliations);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.KnownFailure, action.State);
        Assert.Null(action.DispatchStartedAt);
        Assert.Contains("policy changed before dispatch", action.ResultSummary, StringComparison.OrdinalIgnoreCase);
        var reset = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Pending, reset.Decision);
        Assert.Null(reset.ExecutedAt);
    }

    [Fact]
    public async Task PolicyDenialBeforeDispatchClosesUnstartedActionAndFailsClosed()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AmbiguousScaleTool(Now);
        var model = new ScriptedAgentModel(ScaleCall(3));
        var first = CreateRunner(store, model, tool);
        var waiting = await first.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        // A stricter policy rule now rejects the stored replica count before dispatch.
        var stricter = CreateRunner(store, model, tool, maxReplicas: 2);
        var failed = await stricter.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal("approval_policy_denied", failed.FailureReason);
        Assert.Equal(0, tool.Writes);
        var action = Assert.Single(store.Actions);
        Assert.Equal(ActionExecutionState.KnownFailure, action.State);
        Assert.Null(action.DispatchStartedAt);
        Assert.Contains("policy denied execution before dispatch", action.ResultSummary, StringComparison.OrdinalIgnoreCase);
    }

    private static AgentRunner CreateRunner(
        IAgentRunStore store, IAgentModel model, IAgentTool tool,
        string[]? allowedTools = null, int maxReplicas = 4)
    {
        var options = Options.Create(new AgentOptions
        {
            MaxSteps = 6,
            TimeoutSeconds = 30,
            MaxObservationChars = 4000,
            MaxGoalChars = 500,
            RunLeaseSeconds = 300,
            AllowedTools = allowedTools ?? [],
            ApprovalEnvironment = "development",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "scale_deployment",
                    Environment = "development",
                    Action = "require_approval",
                    MaxReplicas = maxReplicas,
                    AllowedDeployments = ["payments-api"]
                }
            ]
        });
        return new AgentRunner(store, new ToolRegistry([tool]), model, options,
            new FixedTimeProvider(Now), NullLogger<AgentRunner>.Instance);
    }

    private static string ScaleCall(int replicas) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            thought = "scale the deployment",
            action = "tool",
            tool = "scale_deployment",
            arguments = new Dictionary<string, string>
            {
                ["service"] = "payments-api",
                ["replicas"] = replicas.ToString()
            }
        });

    private static string Answer(string answer) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });

    private sealed class AmbiguousScaleTool(DateTimeOffset now) : IAgentTool, IActionReconciler
    {
        public int Writes { get; private set; }
        public int Reconciliations { get; private set; }
        public bool ApplyOnWrite { get; init; }
        public bool ReconcileObserves { get; init; } = true;
        public int DesiredReplicas { get; set; } = 2;
        public int ReadyReplicas { get; set; } = 2;
        public string Message { get; init; } =
            "The Kubernetes API request timed out after the scale request was sent; the change may have been applied.";

        public ToolDescriptor Descriptor { get; } = new(
            "scale_deployment", "Scale one deployment.",
            [
                new ToolParameter("service", "string", "Deployment name."),
                new ToolParameter("replicas", "string", "Desired replicas.")
            ],
            RequiresApproval: true);

        public Task<ToolResult> InvokeAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            Writes++;
            if (ApplyOnWrite && int.TryParse(arguments["replicas"], out var requested))
                DesiredReplicas = requested;
            return Task.FromResult(ToolResult.Unknown(Message));
        }

        public Task<ActionReconciliationEvidence> ReconcileAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            Reconciliations++;
            if (!ReconcileObserves)
            {
                return Task.FromResult(new ActionReconciliationEvidence(
                    false, null, "The read-only deployment read was unavailable.", "test reconciler", now));
            }
            var requested = int.Parse(arguments["replicas"]);
            var observed = DesiredReplicas == requested;
            return Task.FromResult(new ActionReconciliationEvidence(
                true, observed,
                $"Deployment 'payments-api' reports desired={DesiredReplicas} and ready={ReadyReplicas}.",
                "test reconciler", now, DesiredReplicas, ReadyReplicas));
        }
    }

    private sealed class BlockingPrivilegedTool(DateTimeOffset now) : IAgentTool, IActionReconciler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Writes { get; private set; }
        public int Reconciliations { get; private set; }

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
            Writes++;
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ToolResult.Ok("unreachable");
        }

        public Task<ActionReconciliationEvidence> ReconcileAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            Reconciliations++;
            return Task.FromResult(new ActionReconciliationEvidence(
                true, true, "Deployment reports desired=3 and ready=2.", "test reconciler", now, 3, 2));
        }
    }

    private sealed class RecordingAudit : IAuditLog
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
