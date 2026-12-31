using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Application.Prompts;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Application.Agent;

public interface IAgentRunner
{
    Task<AgentRun> StartAsync(StartAgentRun command, string userId, AccessScope scope, CancellationToken ct);
    Task<AgentRun> ResumeAsync(Guid runId, string userId, AccessScope scope, CancellationToken ct);

    /// <summary>
    /// Continues a run that the durable queue already claimed atomically (Queued to Running).
    /// The worker owns that claim, so no second resume transition is attempted.
    /// </summary>
    Task<AgentRun> ExecuteClaimedAsync(AgentRun run, CancellationToken ct);
}

/// <summary>
/// The bounded plan-act-observe loop. Each turn asks the model for exactly one action, applies the
/// guardrails, records the step, and stops at a step or time budget. Nothing here trusts the model:
/// tool names, arguments and approvals are validated against the registry and the store.
/// </summary>
public sealed class AgentRunner(
    IAgentRunStore runs,
    IToolRegistry tools,
    IAgentModel model,
    IOptions<AgentOptions> options,
    TimeProvider clock,
    ILogger<AgentRunner> logger,
    IPromptRegistry? prompts = null,
    IApprovalPolicyEvaluator? approvalPolicies = null,
    IAuditLog? audit = null,
    IOptions<IntegrationOptions>? integrations = null,
    IModelSelectionService? modelSelection = null) : IAgentRunner
{
    private IPromptRegistry Prompts => prompts ?? PromptRegistry.Default;

    private Task<ApprovalPolicyCheck> EvaluatePolicyAsync(
        string tenantId, ToolDescriptor descriptor, IReadOnlyDictionary<string, string> arguments, CancellationToken ct) =>
        approvalPolicies is not null
            ? approvalPolicies.EvaluateAsync(tenantId, descriptor, arguments, ct)
            : Task.FromResult(ApprovalRules.Evaluate(options.Value,
                integrations?.Value ?? new IntegrationOptions(), descriptor, arguments));

    private string FingerprintFor(ToolDescriptor descriptor, AgentOptions settings) =>
        ToolPolicy.Fingerprint(descriptor, settings, integrations?.Value);

    private async Task AuditPolicyAsync(
        AgentRun run, string actor, ApprovalPolicyCheck policy, string decision, string phase, CancellationToken ct)
    {
        if (audit is null) return;
        var displayName = string.Equals(actor, run.CreatedBy, StringComparison.Ordinal)
            ? run.CreatedByDisplayName
            : null;
        await audit.RecordAsync(run.TenantId, actor, displayName, "agent.approval.policy", "agent_run", run.Id.ToString(),
            $"tool={policy.Tool};environment={policy.Environment};rule={policy.Rule};decision={decision};phase={phase}",
            null, ct);
    }

    public const int MinGoalLength = 5;

    public async Task<AgentRun> StartAsync(StartAgentRun command, string userId, AccessScope scope, CancellationToken ct)
    {
        var goal = (command.Goal ?? string.Empty).Trim();
        var settings = options.Value;
        if (goal.Length is < MinGoalLength || goal.Length > settings.MaxGoalChars)
            throw new DocumentValidationException(
                $"A goal must be between {MinGoalLength} and {settings.MaxGoalChars} characters.");

        var now = clock.GetUtcNow();
        var model = modelSelection is null ? null : await modelSelection.GetActiveModelAsync(ct);
        var playbook = command.Playbook;
        var run = new AgentRun(Guid.NewGuid(), scope.TenantId, userId, goal, AgentRunStatus.Running,
            StepsUsed: 0, MaxSteps: settings.MaxSteps, CreatedAt: now, UpdatedAt: now,
            ScopeUserIds: scope.UserIds.ToArray(),
            ScopeGroups: scope.Groups.ToArray(),
            ScopeRoles: scope.Roles.ToArray(),
            ScopeIsAdministrator: scope.IsAdministrator,
            Model: model,
            PlaybookId: playbook?.PlaybookId,
            PlaybookName: playbook?.Name,
            PlaybookVersion: playbook?.Version,
            Playbook: playbook,
            CreatedByDisplayName: command.CreatedByDisplayName);
        await runs.SaveRunAsync(run, ct);
        AgentTelemetry.RunsStarted.Add(1);
        logger.LogInformation("Agent run {RunId} started (tenant {TenantId}, max steps {MaxSteps})",
            run.Id, scope.TenantId, run.MaxSteps);
        return await ExecuteAsync(run, userId, scope, resumePendingCall: false, ct);
    }

    public async Task<AgentRun> ResumeAsync(Guid runId, string userId, AccessScope scope, CancellationToken ct)
    {
        var run = await runs.GetRunAsync(runId, scope.TenantId, ct)
                  ?? throw new ResourceNotFoundException("The agent run was not found.");
        if (run.Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled)
            return run;

        var now = clock.GetUtcNow();
        // Conditional: only a waiting or queued run can be claimed by this driver. A run that is
        // already Running belongs to another active driver (the original runner or the queue
        // worker), so a resume racing it returns the stored run instead of starting a second loop.
        if (!await runs.TryResumeAsync(run.Id, scope.TenantId, now, ct))
            return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
        logger.LogInformation("Agent run {RunId} resumed", run.Id);
        var resumed = run with { Status = AgentRunStatus.Running, UpdatedAt = now };
        return await ExecuteAsync(resumed, userId, scope, resumePendingCall: true, ct);
    }

    public Task<AgentRun> ExecuteClaimedAsync(AgentRun run, CancellationToken ct) =>
        ExecuteAsync(run, run.CreatedBy, run.ToAccessScope(), resumePendingCall: true, ct);

    private async Task<AgentRun> ExecuteAsync(
        AgentRun run, string userId, AccessScope scope, bool resumePendingCall, CancellationToken ct)
    {
        using var activity = AgentTelemetry.ActivitySource.StartActivity("agent.run");
        activity?.SetTag("agent.run.id", run.Id);
        activity?.SetTag("agent.prompt.version", Prompts.AgentSystem.Version);
        var startedAt = clock.GetUtcNow();
        var result = await ExecuteCoreAsync(run, userId, scope, resumePendingCall, ct);
        activity?.SetTag("agent.run.outcome", result.Status.ToString());
        activity?.SetTag("agent.run.steps", result.StepsUsed);
        if (result.FailureReason is not null) activity?.SetTag("agent.run.failure_reason", result.FailureReason);
        RecordExecution(result, startedAt);
        return result;
    }

    private async Task<AgentRun> ExecuteCoreAsync(
        AgentRun run, string userId, AccessScope scope, bool resumePendingCall, CancellationToken ct)
    {
        var settings = options.Value;
        var steps = (await runs.ListStepsAsync(run.Id, ct)).OrderBy(step => step.Sequence).ToList();
        var sequence = steps.Count == 0 ? 0 : steps[^1].Sequence;
        var decisions = run.StepsUsed;
        var delegations = 0;
        // The budget bounds one driving call, not wall-clock time spent waiting for a queue slot or
        // a human approval. Otherwise a run paused for ten minutes would fail the moment it resumed.
        var deadline = clock.GetUtcNow().AddSeconds(settings.TimeoutSeconds);
        string? lastError = null;
        var malformedResponses = 0;

        if (resumePendingCall)
        {
            var resumed = await ResumePendingCallAsync(run, userId, scope, steps, sequence, ct);
            if (resumed.Waiting) return resumed.Run;
            // The resume path can also end the run itself (an approval that expired, for example).
            // Never keep planning for a run that is already terminal.
            if (resumed.Run.Status is AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Completed)
                return resumed.Run;
            sequence = resumed.Sequence;
            lastError = resumed.Error;
        }

        while (decisions < run.MaxSteps)
        {
            if (clock.GetUtcNow() > deadline)
                return await FailAsync(run, "time_budget_exhausted", decisions, ct);

            // Heartbeat before the slow part of the turn so a live run never looks abandoned to the
            // recovery sweep. A failed heartbeat means the run was cancelled or recovered elsewhere.
            var heartbeat = clock.GetUtcNow();
            if (!await runs.TouchRunningAsync(run.Id, scope.TenantId, heartbeat, ct))
                return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
            run = run with { UpdatedAt = heartbeat };

            var request = new AgentModelRequest(
                AgentPromptBuilder.BuildSystemPrompt(
                    ToolCatalog(settings, run), SpecialistCatalog(settings, run), Prompts.AgentSystem.Text),
                AgentPromptBuilder.BuildUserPrompt(run.Goal, steps, lastError));

            AgentModelResponse? response = null;
            using var modelActivity = AgentTelemetry.ActivitySource.StartActivity("agent.model");
            var modelStartedAt = clock.GetUtcNow();
            try
            {
                for (var attempt = 1; attempt <= settings.MaxModelCallAttempts; attempt++)
                {
                    try
                    {
                        response = await WithHeartbeatAsync(run, scope, () => model.CompleteAsync(request, ct), ct);
                        modelActivity?.SetTag("agent.model.name", response.Model);
                        AgentTelemetry.ModelCalls.Add(1, new KeyValuePair<string, object?>("outcome", "ok"));
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AgentTelemetry.ModelCalls.Add(1, new KeyValuePair<string, object?>("outcome", "error"));
                        // Never log the goal or observations; the goal can contain user data.
                        logger.LogWarning(
                            "Agent model call attempt {Attempt}/{MaxAttempts} failed for run {RunId}: {ErrorType}",
                            attempt, settings.MaxModelCallAttempts, run.Id, ex.GetType().Name);
                    }
                }
            }
            finally
            {
                AgentTelemetry.ModelDuration.Record((clock.GetUtcNow() - modelStartedAt).TotalSeconds);
            }

            if (response is null)
                return await FailAfterModelFailureAsync(run, "model_unavailable",
                    "model output was unavailable after bounded retries", decisions, steps, ct);

            // A cancel or recovery can arrive while the model is thinking; stop before acting on its answer.
            var current = await runs.GetRunAsync(run.Id, scope.TenantId, ct);
            if (current is not null && current.Status != AgentRunStatus.Running)
                return current;

            decisions++;
            var decision = AgentDecisionParser.Parse(response.Text);
            if (decision.Kind != AgentDecisionKind.Invalid && !string.IsNullOrWhiteSpace(decision.Thought))
                await AppendAsync(run, ++sequence, AgentStepKind.Thought,
                    Truncate(decision.Thought.Trim(), settings.MaxObservationChars), null, null, null, steps, ct);

            if (decision.Kind == AgentDecisionKind.Invalid)
            {
                malformedResponses++;
                RecordGuardrail("invalid_json");
                var error = decision.Error ?? "Invalid model response.";
                lastError = $"{error} Reply with exactly one JSON object in the required format. " +
                            "Do not use prose, code fences or markdown. Do not repeat an action that already has an outcome.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail,
                    error, null, null, null, steps, ct);
                if (malformedResponses > settings.MaxMalformedResponseRetries)
                    return await FailAfterModelFailureAsync(run, "model_invalid_response",
                        $"model returned invalid output {malformedResponses} time(s); last error: {error}",
                        decisions, steps, ct);
                continue;
            }

            malformedResponses = 0;

            if (decision.Kind == AgentDecisionKind.Answer)
            {
                var playbookProblem = ValidatePlaybookAnswer(run, steps);
                if (playbookProblem is not null)
                {
                    RecordGuardrail(run.Playbook is null || playbookProblem.Contains("verification", StringComparison.OrdinalIgnoreCase)
                        ? "playbook_verification_required"
                        : "playbook_evidence_required");
                    lastError = playbookProblem;
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, playbookProblem, null, null, null, steps, ct);
                    continue;
                }

                var answer = decision.Answer!.Trim();
                await AppendAsync(run, ++sequence, AgentStepKind.Answer, answer, null, null, null, steps, ct);
                var completedAt = clock.GetUtcNow();
                var completed = run with
                {
                    Status = AgentRunStatus.Completed,
                    Answer = answer,
                    StepsUsed = decisions,
                    UpdatedAt = completedAt,
                    CompletedAt = completedAt
                };
                // Conditional: a cancel or recovery that landed while the model answered wins.
                if (!await runs.TryCompleteAsync(run.Id, scope.TenantId, AgentRunStatus.Running,
                        decisions, answer, completedAt, completedAt, ct))
                    return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
                logger.LogInformation("Agent run {RunId} completed in {Steps} decisions", run.Id, decisions);
                return completed;
            }

            if (decision.Kind == AgentDecisionKind.ParallelTools)
            {
                var calls = decision.Calls ?? [];
                var problem = ValidateParallelCalls(calls, run, settings, out var batch);
                if (problem is not null)
                {
                    RecordGuardrail("invalid_parallel_batch");
                    lastError = problem;
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, problem, null, null, null, steps, ct);
                    continue;
                }

                var batchSequence = await ExecuteParallelAsync(run, userId, scope, batch, sequence, steps, ct);
                if (batchSequence is null)
                    return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
                sequence = batchSequence.Value;
                var parallelUpdatedAt = clock.GetUtcNow();
                if (!await runs.TryUpdateProgressAsync(run.Id, scope.TenantId, AgentRunStatus.Running,
                        decisions, parallelUpdatedAt, ct))
                    return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
                run = run with { StepsUsed = decisions, UpdatedAt = parallelUpdatedAt };
                continue;
            }

            if (decision.Kind == AgentDecisionKind.Delegate)
            {
                var specialist = SpecialistCatalog(settings, run)
                    .FirstOrDefault(agent => string.Equals(agent.Name, decision.Agent, StringComparison.OrdinalIgnoreCase));
                if (specialist is null)
                {
                    RecordGuardrail("unknown_specialist");
                    lastError = $"Unknown specialist '{decision.Agent}'. Delegate only to a listed specialist.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        decision.Agent, null, null, steps, ct);
                    continue;
                }

                if (delegations >= MaxDelegations)
                {
                    RecordGuardrail("delegation_budget_exhausted");
                    lastError = "No further delegation is allowed; use the findings you already have.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        specialist.Name, null, null, steps, ct);
                    continue;
                }

                delegations++;
                AgentTelemetry.Delegations.Add(1, new KeyValuePair<string, object?>("agent", specialist.Name));
                var delegation = await RunSubAgentAsync(run, userId, scope, specialist, decision.Task!,
                    decisions, sequence, steps, ct);
                sequence = delegation.Sequence;
                decisions += delegation.Decisions;
                lastError = delegation.Error;
                // The delegation stopped because the run lost its lease (cancelled or recovered
                // elsewhere); nothing may be recorded against it.
                if (delegation.Stopped)
                    return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
                await AppendAsync(run, ++sequence, AgentStepKind.SubAgent,
                    Truncate($"{specialist.Name}: {delegation.Answer}", settings.MaxObservationChars),
                    specialist.Name, decision.Task, delegation.Answer, steps, ct);
                var delegatedSteps = Math.Min(decisions, run.MaxSteps);
                var delegationUpdatedAt = clock.GetUtcNow();
                if (!await runs.TryUpdateProgressAsync(run.Id, scope.TenantId, AgentRunStatus.Running,
                        delegatedSteps, delegationUpdatedAt, ct))
                    return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
                run = run with { StepsUsed = delegatedSteps, UpdatedAt = delegationUpdatedAt };
                continue;
            }

            var tool = tools.Find(decision.Tool!);
            if (tool is null)
            {
                RecordGuardrail("unknown_tool");
                lastError = $"Unknown tool '{decision.Tool}'. Use one of the listed tools.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError, decision.Tool, null, null, steps, ct);
                continue;
            }

            if (!IsAllowed(settings, run, tool.Descriptor.Name))
            {
                RecordGuardrail("tool_disabled");
                lastError = $"Tool '{tool.Descriptor.Name}' is disabled for this environment or by the active playbook.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                    tool.Descriptor.Name, null, null, steps, ct);
                continue;
            }

            var arguments = decision.Arguments ?? new Dictionary<string, string>();
            var missing = tool.Descriptor.Parameters
                .Where(parameter => parameter.Required &&
                                    (!arguments.TryGetValue(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value)))
                .Select(parameter => parameter.Name)
                .ToArray();
            if (missing.Length > 0)
            {
                RecordGuardrail("missing_arguments");
                lastError = $"Missing required argument(s): {string.Join(", ", missing)}.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                    tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                continue;
            }

            var missingEvidence = MissingPlaybookEvidence(run, steps);
            if (tool.Descriptor.RequiresApproval && missingEvidence is not null)
            {
                RecordGuardrail("playbook_evidence_required");
                lastError = missingEvidence;
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                    tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                continue;
            }

            ApprovalPolicyCheck? policy = null;
            if (tool.Descriptor.RequiresApproval)
            {
                // An unresolved unknown outcome needs an operator or human decision before any new
                // write. Never let the model continue writing past an ambiguous privileged result.
                var priorUnknown = (await runs.ListActionsAsync(run.Id, ct))
                    .FirstOrDefault(record => record.State == ActionExecutionState.OutcomeUnknown);
                if (priorUnknown is not null)
                {
                    RecordGuardrail("action_outcome_unknown");
                    lastError = $"An earlier approved action outcome is unknown (operation {priorUnknown.OperationId}). " +
                                "Do not retry it or start another privileged write; an operator or human decision is required.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                    continue;
                }
                policy = await EvaluatePolicyAsync(scope.TenantId, tool.Descriptor, arguments, ct);
                if (!policy.Allowed)
                {
                    RecordGuardrail("approval_policy_denied");
                    lastError = $"Tool '{tool.Descriptor.Name}' is blocked by approval policy: {policy.Reason ?? policy.Summary}";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                    await AuditPolicyAsync(run, userId, policy, "denied", "request", ct);
                    continue;
                }
                await AuditPolicyAsync(run, userId, policy, "allowed", "request", ct);
            }

            ApprovalRequest? approval = null;
            if (tool.Descriptor.RequiresApproval)
            {
                var hash = HashArguments(arguments);
                approval = await runs.FindApprovalAsync(run.Id, tool.Descriptor.Name, hash, ct);

                if (approval is null)
                {
                    var pending = new ApprovalRequest(Guid.NewGuid(), run.Id, scope.TenantId,
                        tool.Descriptor.Name, hash, Serialize(arguments), userId,
                        ApprovalDecision.Pending, clock.GetUtcNow(),
                        PolicyFingerprint: FingerprintFor(tool.Descriptor, settings),
                        RequestedByDisplayName: run.CreatedByDisplayName);
                    await runs.SaveApprovalAsync(pending, ct);
                    AgentTelemetry.ApprovalsRequested.Add(1,
                        new KeyValuePair<string, object?>("tool", tool.Descriptor.Name));
                    await AppendAsync(run, ++sequence, AgentStepKind.Approval,
                        $"Approval requested for '{tool.Descriptor.Name}'. Policy: {policy!.Summary}", tool.Descriptor.Name,
                        Serialize(arguments), null, steps, ct);

                    var waitingAt = clock.GetUtcNow();
                    var waiting = run with
                    {
                        Status = AgentRunStatus.WaitingForApproval,
                        StepsUsed = decisions,
                        UpdatedAt = waitingAt
                    };
                    if (!await runs.TryMarkWaitingAsync(run.Id, scope.TenantId, AgentRunStatus.Running,
                            decisions, waitingAt, ct))
                    {
                        // Cancelled or recovered while the request was being stored: do not leave an
                        // actionable approval behind on a run that is no longer waiting.
                        await runs.TryRejectPendingApprovalAsync(pending.Id, scope.TenantId,
                            waitingAt, "Run is no longer running.", ct);
                        return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
                    }
                    logger.LogInformation("Agent run {RunId} waiting for approval of {Tool}", run.Id, tool.Descriptor.Name);
                    return waiting;
                }

                if (approval.Decision == ApprovalDecision.Pending)
                {
                    var waitingAt = clock.GetUtcNow();
                    var waiting = run with { Status = AgentRunStatus.WaitingForApproval, StepsUsed = decisions, UpdatedAt = waitingAt };
                    if (!await runs.TryMarkWaitingAsync(run.Id, scope.TenantId, AgentRunStatus.Running,
                            decisions, waitingAt, ct))
                        return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
                    return waiting;
                }

                if (approval.Decision == ApprovalDecision.Rejected)
                {
                    RecordGuardrail("approval_rejected");
                    lastError = $"Tool '{tool.Descriptor.Name}' was rejected. Do not retry it; explain the blocker instead.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                    continue;
                }

                if (approval.Decision == ApprovalDecision.Denied)
                {
                    RecordGuardrail("approval_policy_denied");
                    lastError = $"Tool '{tool.Descriptor.Name}' was denied by approval policy. Do not retry it.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                    continue;
                }

                if (approval.Decision == ApprovalDecision.Expired)
                {
                    RecordGuardrail("approval_expired");
                    lastError = ApprovalPolicy.ExpiredMessage;
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                    continue;
                }

                if (approval.ExecutedAt is not null)
                {
                    RecordGuardrail("already_executed");
                    lastError = $"Tool '{tool.Descriptor.Name}' was already executed for this request. Do not repeat it.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        tool.Descriptor.Name, null, null, steps, ct);
                    continue;
                }

                // Defense in depth: only an explicit Approved decision may reach ExecuteToolAsync.
                if (approval.Decision != ApprovalDecision.Approved)
                {
                    RecordGuardrail("approval_not_approved");
                    lastError = $"Tool '{tool.Descriptor.Name}' has an approval state that cannot execute.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, lastError,
                        tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                    continue;
                }
            }

            var executed = await ExecuteToolAsync(run, tool, arguments, approval, userId, scope, sequence, steps, ct);
            if (executed.Sequence is null)
                return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
            sequence = executed.Sequence.Value;
            if (executed.OutcomeUnknown)
                return await FailAsync(run, "action_outcome_unknown", decisions, ct);
            var toolUpdatedAt = clock.GetUtcNow();
            if (!await runs.TryUpdateProgressAsync(run.Id, scope.TenantId, AgentRunStatus.Running,
                    decisions, toolUpdatedAt, ct))
                return await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run;
            run = run with { StepsUsed = decisions, UpdatedAt = toolUpdatedAt };
        }

        return await FailAsync(run, "step_budget_exhausted", decisions, ct);
    }

    /// <summary>
    /// Applies the decision that paused the run: an approved call runs once, a rejected one becomes a
    /// guardrail, and a still-pending one leaves the run waiting. This is why the stored arguments,
    /// not the model, decide what executes after an approval.
    /// </summary>
    private async Task<(bool Waiting, AgentRun Run, int Sequence, string? Error)> ResumePendingCallAsync(
        AgentRun run, string userId, AccessScope scope, List<AgentStep> steps, int sequence, CancellationToken ct)
    {
        var settings = options.Value;
        var approval = await runs.GetLatestApprovalAsync(run.Id, ct);
        if (approval is null)
            return (false, run, sequence, null);

        var now = clock.GetUtcNow();
        var action = await runs.GetLatestActionAsync(approval.Id, run.TenantId, ct);

        // Expired is terminal: an approval the system retired must never be executed, even if this
        // resume raced the expiry sweep.
        if (approval.Decision == ApprovalDecision.Expired)
        {
            if (action is { State: ActionExecutionState.ApprovedNotStarted })
                await runs.TryCloseUnstartedActionAsync(action.Id, run.TenantId,
                    "Approval expired before dispatch; no request was sent.", now, ct);
            return await ExpireApprovalAsync(run, approval, steps, sequence, ct);
        }

        if (approval.Decision == ApprovalDecision.Pending)
        {
            // A pending request that outlived the window is not actionable any more. The sweep would
            // fail it on its next pass; doing it here keeps the resume path from waiting forever.
            if (ApprovalPolicy.IsExpired(approval, settings, now))
                return await ExpireApprovalAsync(run, approval, steps, sequence, ct);
            var waitingAt = clock.GetUtcNow();
            var waiting = run with { Status = AgentRunStatus.WaitingForApproval, UpdatedAt = waitingAt };
            if (!await runs.TryMarkWaitingAsync(run.Id, run.TenantId, AgentRunStatus.Running,
                    run.StepsUsed, waitingAt, ct))
                return (false, await runs.GetRunAsync(run.Id, run.TenantId, ct) ?? run, sequence, null);
            return (true, waiting, sequence, null);
        }

        if (approval.Decision == ApprovalDecision.Rejected)
        {
            RecordGuardrail("approval_rejected");
            var error = $"Tool '{approval.ToolName}' was rejected. Do not retry it; explain the blocker instead.";
            await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, error, approval.ToolName, null, null, steps, ct);
            return (false, run, sequence, error);
        }

        if (approval.Decision == ApprovalDecision.Denied)
        {
            RecordGuardrail("approval_policy_denied");
            var error = $"Tool '{approval.ToolName}' was denied by approval policy. Do not retry it.";
            await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, error, approval.ToolName, null, null, steps, ct);
            return (false, run, sequence, error);
        }

        if (approval.ExecutedAt is not null)
        {
            if (action is { State: ActionExecutionState.DispatchStarted })
                return await RecoverInterruptedActionAsync(run, approval, action, steps, sequence, ct);
            if (action is { State: ActionExecutionState.OutcomeUnknown })
                return await FailUnknownActionAsync(run, approval, action, steps, sequence, ct);
            RecordGuardrail("already_executed");
            return (false, run, sequence, $"Tool '{approval.ToolName}' was already executed. Do not repeat it.");
        }

        // Defense in depth: only an explicit Approved decision may reach the tool. Any unknown or
        // non-approved state stops the run instead of falling through to execution.
        if (approval.Decision != ApprovalDecision.Approved)
        {
            RecordGuardrail("approval_not_approved");
            var notApproved = $"Tool '{approval.ToolName}' is not approved and cannot execute.";
            await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, notApproved,
                approval.ToolName, null, null, steps, ct);
            return (false, await FailAsync(run, ApprovalPolicy.NotApprovedFailureReason, run.StepsUsed, ct),
                sequence, notApproved);
        }

        // Approved, not yet executed, but past the window: a decision taken just before the deadline
        // must not run the stored call just after it.
        if (ApprovalPolicy.IsExpired(approval, settings, now))
        {
            if (action is { State: ActionExecutionState.ApprovedNotStarted })
                await runs.TryCloseUnstartedActionAsync(action.Id, run.TenantId,
                    "Approval expired before dispatch; no request was sent.", now, ct);
            return await ExpireApprovalAsync(run, approval, steps, sequence, ct);
        }

        var tool = tools.Find(approval.ToolName);
        if (tool is null)
        {
            RecordGuardrail("unknown_tool");
            var error = $"Unknown tool '{approval.ToolName}'.";
            await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, error, approval.ToolName, null, null, steps, ct);
            return (false, run, sequence, error);
        }

        if (!IsAllowed(settings, run, tool.Descriptor.Name))
        {
            RecordGuardrail("tool_disabled");
            var error = $"Tool '{tool.Descriptor.Name}' is disabled for this environment or by the active playbook.";
            await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, error,
                tool.Descriptor.Name, null, null, steps, ct);
            return (false, run, sequence, error);
        }

        // Re-check the current policy for the stored arguments immediately before execution. A
        // policy change can disable the tool or make the request exceed a new limit; then it must
        // never reach the integration, even though a person approved it under the older policy.
        var arguments = DeserializeArguments(approval.Arguments);
        if (tool.Descriptor.RequiresApproval)
        {
            // Persist the durable intent before any policy re-check or dispatch. A policy change,
            // expiry or denial can then close an unstarted intent as KnownFailure without ever
            // creating a DispatchStarted record or sending a write.
            var currentFingerprint = FingerprintFor(tool.Descriptor, settings);
            var intentFingerprint = approval.PolicyFingerprint ?? currentFingerprint;
            action = await runs.EnsureActionAsync(new ActionRecord(
                Guid.NewGuid(), run.Id, scope.TenantId, approval.Id, tool.Descriptor.Name,
                approval.Arguments, approval.ArgumentsHash, intentFingerprint,
                ActionExecutionState.ApprovedNotStarted, now, UpdatedAt: now), ct);

            var policy = await EvaluatePolicyAsync(scope.TenantId, tool.Descriptor, arguments, ct);
            if (!policy.Allowed)
            {
                RecordGuardrail("approval_policy_denied");
                var reason = policy.Reason ?? policy.Summary;
                await runs.TryCloseUnstartedActionAsync(action.Id, run.TenantId,
                    $"Current approval policy denied execution before dispatch: {reason}", now, ct);
                if (approval.Decision != ApprovalDecision.Denied)
                {
                    await runs.SaveApprovalAsync(approval with
                    {
                        Decision = ApprovalDecision.Denied,
                        DecidedBy = "policy",
                        DecidedAt = now,
                        Comment = reason.Length <= 1024 ? reason : reason[..1024],
                        DecidedByDisplayName = null
                    }, ct);
                }
                await AuditPolicyAsync(run, "system", policy, "denied", "execution", ct);
                var deniedMessage =
                    $"The current approval policy does not allow this call; the run stopped without executing it. Policy: {policy.Summary}";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, deniedMessage,
                    approval.ToolName, approval.Arguments, null, steps, ct);
                return (false, await FailAsync(run, ApprovalPolicy.DeniedFailureReason, run.StepsUsed, ct),
                    sequence, deniedMessage);
            }

            await AuditPolicyAsync(run, "system", policy, "allowed", "execution", ct);

            // Re-authorize the decision against the tool's policy as it exists now. A decision made
            // before a deployment cannot execute under different privileges; it goes back to pending.
            var fingerprint = FingerprintFor(tool.Descriptor, settings);
            if (approval.PolicyFingerprint is not null && approval.PolicyFingerprint != fingerprint)
            {
                RecordGuardrail("approval_stale");
                var waitingAt = clock.GetUtcNow();
                var waiting = run with
                {
                    Status = AgentRunStatus.WaitingForApproval,
                    UpdatedAt = waitingAt
                };
                // Conditional: a cancel or recovery wins over the stale reset and the approval is
                // left alone rather than being made pending on a terminal run.
                if (!await runs.TryMarkWaitingAsync(run.Id, run.TenantId, AgentRunStatus.Running,
                        run.StepsUsed, waitingAt, ct))
                    return (false, await runs.GetRunAsync(run.Id, run.TenantId, ct) ?? run, sequence, null);
                await runs.TryCloseUnstartedActionAsync(action.Id, run.TenantId,
                    "The approval policy changed before dispatch; a fresh approval is required and no request was sent.",
                    clock.GetUtcNow(), ct);
                await runs.SaveApprovalAsync(approval with
                {
                    Decision = ApprovalDecision.Pending,
                    DecidedBy = null,
                    DecidedAt = null,
                    Comment = null,
                    PolicyFingerprint = fingerprint,
                    DecidedByDisplayName = null
                }, ct);
                var message = $"The tool's approval policy changed; a person must approve it again. Policy: {policy.Summary}";
                await AppendAsync(run, ++sequence, AgentStepKind.Approval, message,
                    approval.ToolName, approval.Arguments, null, steps, ct);
                logger.LogWarning("Approval for {Tool} on run {RunId} became stale", approval.ToolName, run.Id);
                return (true, waiting, sequence, null);
            }
            if (approval.PolicyFingerprint is null)
                approval = approval with { PolicyFingerprint = fingerprint };
        }

        var executed = await ExecuteToolAsync(run, tool, arguments, approval, userId, scope, sequence, steps, ct);
        if (executed.Sequence is null)
            return (true, await runs.GetRunAsync(run.Id, scope.TenantId, ct) ?? run, sequence, null);
        if (executed.OutcomeUnknown)
        {
            var failed = await FailAsync(run, "action_outcome_unknown", run.StepsUsed, ct);
            return (false, failed, executed.Sequence.Value,
                "The approved action outcome is unknown. The run stopped without an automatic retry.");
        }
        return (false, run, executed.Sequence.Value, null);
    }

    /// <summary>
    /// Ends a run whose approval is no longer actionable. The approval is marked expired so it can
    /// never be decided later, and the run fails as <c>approval_expired</c> instead of waiting
    /// forever. The caller returns <paramref name="Run"/> unchanged because it is already terminal.
    /// </summary>
    private async Task<(bool Waiting, AgentRun Run, int Sequence, string? Error)> ExpireApprovalAsync(
        AgentRun run, ApprovalRequest approval, List<AgentStep> steps, int sequence, CancellationToken ct)
    {
        if (approval.Decision != ApprovalDecision.Expired)
        {
            // Conditional: a decision taken between the read above and this write must not be erased by
            // the expiry. Losing the race keeps the human's answer on record, and the call still never
            // runs because this path only fails the run.
            var retired = await runs.TryDecideApprovalAsync(approval.Id, approval.TenantId,
                ApprovalDecision.Expired, "system", clock.GetUtcNow(), ApprovalPolicy.ExpiredComment,
                approval.PolicyFingerprint, ct);
            if (retired) AgentTelemetry.ApprovalsExpired.Add(1);
        }

        RecordGuardrail("approval_expired");
        await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, ApprovalPolicy.ExpiredMessage,
            approval.ToolName, null, null, steps, ct);
        logger.LogWarning("Approval for {Tool} on run {RunId} expired; the run was stopped",
            approval.ToolName, run.Id);
        return (false, await FailAsync(run, ApprovalPolicy.ExpiredFailureReason, run.StepsUsed, ct),
            sequence, ApprovalPolicy.ExpiredMessage);
    }

    /// <summary>
    /// Executes one tool, extending the run lease first. A privileged call is claimed atomically
    /// before dispatch; if the claim is lost or the result is ambiguous, nothing is retried and the
    /// run stops on an unknown outcome. Returns a null sequence when the lease is gone.
    /// </summary>
    private async Task<(int? Sequence, bool OutcomeUnknown)> ExecuteToolAsync(
        AgentRun run, IAgentTool tool, IReadOnlyDictionary<string, string> arguments, ApprovalRequest? approval,
        string userId, AccessScope scope, int sequence, List<AgentStep> steps, CancellationToken ct)
    {
        if (!await HeartbeatAsync(run, scope, ct))
            return (null, false);

        ActionRecord? action = null;
        if (approval is not null)
        {
            var claimAt = clock.GetUtcNow();
            var fingerprint = approval.PolicyFingerprint ?? FingerprintFor(tool.Descriptor, options.Value);
            var intent = new ActionRecord(
                Guid.NewGuid(), run.Id, scope.TenantId, approval.Id, tool.Descriptor.Name,
                approval.Arguments, approval.ArgumentsHash, fingerprint,
                ActionExecutionState.ApprovedNotStarted, claimAt, UpdatedAt: claimAt);
            var ensured = await runs.EnsureActionAsync(intent, ct);
            action = await runs.TryClaimActionAsync(
                ensured.Id, scope.TenantId, ensured.PolicyFingerprint, claimAt, ct);
            if (action is null)
            {
                var latest = await runs.GetLatestActionAsync(approval.Id, scope.TenantId, ct);
                if (latest is { State: ActionExecutionState.OutcomeUnknown })
                {
                    RecordGuardrail("action_outcome_unknown");
                    var unknown = $"Outcome unknown for approved action '{tool.Descriptor.Name}' " +
                                  $"(operation {latest.OperationId}). The approval was consumed and no automatic retry " +
                                  "was performed. An operator or human decision is required before any new write.";
                    await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, unknown,
                        tool.Descriptor.Name, null, null, steps, ct);
                    return (sequence, true);
                }

                RecordGuardrail("already_executed");
                var already = $"Tool '{tool.Descriptor.Name}' was already executed for this request. Do not repeat it.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, already,
                    tool.Descriptor.Name, null, null, steps, ct);
                return (sequence, false);
            }
        }

        using var activity = AgentTelemetry.ActivitySource.StartActivity("agent.tool");
        activity?.SetTag("agent.tool.name", tool.Descriptor.Name);
        var callSummary = action is null || approval is null
            ? $"Calling {tool.Descriptor.Name}."
            : $"Approval {approval.Id} was consumed for '{tool.Descriptor.Name}'; dispatch started at " +
              $"{action.DispatchStartedAt:u} (operation {action.OperationId}). Calling {tool.Descriptor.Name}.";
        await AppendAsync(run, ++sequence, AgentStepKind.ToolCall, callSummary,
            tool.Descriptor.Name, Serialize(arguments), null, steps, ct);

        var invocationContext = new ToolInvocationContext(
            scope.TenantId, userId, scope, run.Id, action?.OperationId,
            string.Equals(userId, run.CreatedBy, StringComparison.Ordinal) ? run.CreatedByDisplayName : null);
        ToolResult result;
        OperationCanceledException? cancellation = null;
        var toolStartedAt = clock.GetUtcNow();
        try
        {
            result = await WithHeartbeatAsync(run, scope, () => tool.InvokeAsync(arguments,
                invocationContext, ct), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (action is null) throw;
            result = ToolResult.Unknown(
                $"The tool '{tool.Descriptor.Name}' request timed out or was cancelled after dispatch; the outcome is unknown.");
        }
        catch (OperationCanceledException ex)
        {
            if (action is null) throw;
            cancellation = ex;
            result = ToolResult.Unknown(
                $"The run was cancelled after dispatch started for '{tool.Descriptor.Name}'; no response was recorded.");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Tool {Tool} failed for run {RunId}: {ErrorType}",
                tool.Descriptor.Name, run.Id, ex.GetType().Name);
            result = action is not null
                ? ToolResult.Unknown(
                    $"The tool '{tool.Descriptor.Name}' failed with {ex.GetType().Name} after dispatch; " +
                    "the outcome is unknown and the call will not be retried automatically.")
                : ToolResult.Fail($"The tool '{tool.Descriptor.Name}' failed. Try another approach.");
        }

        var persistenceCt = ct.IsCancellationRequested ? CancellationToken.None : ct;
        ActionRecord? finalizedAction = action;
        if (action is not null)
        {
            var state = result.OutcomeUnknown
                ? ActionExecutionState.OutcomeUnknown
                : result.Succeeded ? ActionExecutionState.ConfirmedSuccess : ActionExecutionState.KnownFailure;
            ActionReconciliationEvidence? reconciliation = null;
            if (state == ActionExecutionState.OutcomeUnknown)
            {
                reconciliation = await ActionReconciliationRunner.ReconcileAsync(
                    tools, action, invocationContext, clock, logger, persistenceCt);
            }

            var completedAt = clock.GetUtcNow();
            var completed = await runs.TryCompleteActionAsync(
                action.Id, scope.TenantId, state, result.Observation, reconciliation, completedAt, persistenceCt);
            if (completed)
            {
                finalizedAction = action with
                {
                    State = state,
                    ResultSummary = result.Observation,
                    Reconciliation = reconciliation,
                    CompletedAt = completedAt,
                    UpdatedAt = completedAt
                };
            }
            else
            {
                finalizedAction = await runs.GetLatestActionAsync(approval!.Id, scope.TenantId, persistenceCt)
                                  ?? action with { State = state, ResultSummary = result.Observation, Reconciliation = reconciliation };
            }
        }

        var outcome = result.OutcomeUnknown ? "outcome_unknown" : result.Succeeded ? "succeeded" : "failed";
        activity?.SetTag("agent.tool.outcome", outcome);
        AgentTelemetry.ToolCalls.Add(1, new TagList
        {
            { "tool", tool.Descriptor.Name },
            { "outcome", outcome }
        });
        AgentTelemetry.ToolDuration.Record((clock.GetUtcNow() - toolStartedAt).TotalSeconds,
            new KeyValuePair<string, object?>("tool", tool.Descriptor.Name));

        var observation = Truncate(result.Observation, options.Value.MaxObservationChars);
        if (cancellation is not null)
        {
            // Best effort: keep the unknown outcome visible even though the caller cancelled the
            // request. The action record and approval consumption are already durable.
            if (finalizedAction is not null && approval is not null)
            {
                var cancelledSummary = ActionOutcomeFormatter.Format(
                    finalizedAction, approval.DecidedBy ?? "an administrator", result, null);
                await TryAppendActionOutcomeBestEffortAsync(
                    run, approval, finalizedAction, result, cancelledSummary, persistenceCt);
            }
            throw new OperationCanceledException("The run was cancelled while an approved action was in flight.", cancellation, ct);
        }

        // A cancel or recovery that arrived during the tool call wins. The action record is already
        // durable; for a privileged call, still add the outcome row without overwriting run state.
        if (!await HeartbeatAsync(run, scope, ct))
        {
            if (finalizedAction is not null && approval is not null)
            {
                var lateSummary = ActionOutcomeFormatter.Format(
                    finalizedAction, approval.DecidedBy ?? "an administrator", result, null);
                await TryAppendActionOutcomeBestEffortAsync(
                    run, approval, finalizedAction, result, lateSummary, CancellationToken.None);
            }
            return (null, false);
        }

        await AppendAsync(run, ++sequence, AgentStepKind.Observation, observation,
            tool.Descriptor.Name, null, observation, steps, ct);

        // A separate durable outcome row shows approval, dispatch start, result or ambiguity and
        // reconciliation evidence, even when the next model call fails.
        if (finalizedAction is not null && approval is not null)
        {
            var outcomeSummary = ActionOutcomeFormatter.Format(
                finalizedAction, approval.DecidedBy ?? "an administrator", result, sequence);
            await AppendAsync(run, ++sequence, AgentStepKind.ActionOutcome, outcomeSummary,
                tool.Descriptor.Name, null, outcomeSummary, steps, ct);
        }

        return (sequence, finalizedAction?.State == ActionExecutionState.OutcomeUnknown);
    }

    private async Task TryAppendActionOutcomeBestEffortAsync(
        AgentRun run, ApprovalRequest approval, ActionRecord action, ToolResult? result,
        string summary, CancellationToken ct)
    {
        try
        {
            var nextSequence = await runs.MaxStepSequenceAsync(run.Id, ct) + 1;
            await runs.TryAppendStepAsync(new AgentStep(
                Guid.NewGuid(), run.Id, nextSequence, AgentStepKind.ActionOutcome, summary,
                action.ToolName, null, result?.Observation, clock.GetUtcNow()), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Late action outcome could not be appended for run {RunId}: {ErrorType}",
                run.Id, ex.GetType().Name);
        }
    }

    /// <summary>
    /// A resume found an approval that was already consumed while the action is still marked
    /// DispatchStarted. The write is never sent again: recovery only reconciles read-only and ends
    /// the run with an unknown outcome.
    /// </summary>
    private async Task<(bool Waiting, AgentRun Run, int Sequence, string? Error)> RecoverInterruptedActionAsync(
        AgentRun run, ApprovalRequest approval, ActionRecord action, List<AgentStep> steps, int sequence,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var context = new ToolInvocationContext(
            run.TenantId, run.CreatedBy, run.ToAccessScope(), run.Id, action.OperationId,
            run.CreatedByDisplayName);
        var reconciliation = await ActionReconciliationRunner.ReconcileAsync(
            tools, action, context, clock, logger, ct);
        const string detail = "The worker stopped after dispatch started and before a result was recorded; recovery did not resend the write.";
        var completed = await runs.TryCompleteActionAsync(
            action.Id, run.TenantId, ActionExecutionState.OutcomeUnknown, detail, reconciliation, now, ct);
        var concluded = completed
            ? action with
            {
                State = ActionExecutionState.OutcomeUnknown,
                ResultSummary = detail,
                Reconciliation = reconciliation,
                CompletedAt = now,
                UpdatedAt = now
            }
            : await runs.GetLatestActionAsync(approval.Id, run.TenantId, ct) ?? action;
        var summary = ActionOutcomeFormatter.Format(
            concluded, approval.DecidedBy ?? "an administrator", null, null);
        await AppendAsync(run, ++sequence, AgentStepKind.ActionOutcome, summary,
            approval.ToolName, null, detail, steps, ct);
        var failed = await FailAsync(run, "action_outcome_unknown", run.StepsUsed, ct);
        return (false, failed, sequence,
            "The approved action outcome is unknown. Recovery did not retry the write.");
    }

    private async Task<(bool Waiting, AgentRun Run, int Sequence, string? Error)> FailUnknownActionAsync(
        AgentRun run, ApprovalRequest approval, ActionRecord action, List<AgentStep> steps, int sequence,
        CancellationToken ct)
    {
        RecordGuardrail("action_outcome_unknown");
        var message = $"The approved action '{approval.ToolName}' has an unknown outcome (operation {action.OperationId}). " +
                      "The approval was consumed and no automatic retry was performed. An operator or human " +
                      "decision is required before any new write.";
        await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, message,
            approval.ToolName, null, null, steps, ct);
        var failed = await FailAsync(run, "action_outcome_unknown", run.StepsUsed, ct);
        return (false, failed, sequence, message);
    }

    /// <summary>
    /// Ends a run when the model cannot produce a usable next decision. The terminal guardrail says
    /// whether anything ran before the failure, so a successful privileged action is never mistaken
    /// for a completed run or for confirmed service recovery. The action itself is never retried.
    /// </summary>
    private async Task<AgentRun> FailAfterModelFailureAsync(
        AgentRun run, string reason, string detail, int decisions, List<AgentStep> steps, CancellationToken ct)
    {
        var hadAction = steps.Any(step => step.Kind == AgentStepKind.ActionOutcome);
        var summary = hadAction
            ? $"Run failed after the approved action executed: {detail}. The action outcome above is preserved " +
              "and was not retried. The run did not complete; check live health before claiming recovery."
            : $"Run failed before any action: {detail}. No approved action was executed.";
        var summarySequence = steps.Count == 0 ? 1 : steps[^1].Sequence + 1;
        await AppendAsync(run, summarySequence, AgentStepKind.Guardrail,
            Truncate(summary, options.Value.MaxObservationChars), null, null, null, steps, ct);
        return await FailAsync(run, reason, decisions, ct);
    }

    private const int MaxDelegations = 2;
    private const int SubAgentMaxSteps = 3;

    /// <summary>Specialists whose tools survive this environment's allow-list and the active playbook.</summary>
    private static IReadOnlyList<SubAgentDescriptor> SpecialistCatalog(AgentOptions settings, AgentRun run) =>
        SubAgentCatalog.Defaults
            .Where(agent => agent.Tools.Any(name => IsAllowed(settings, run, name)))
            .ToArray();

    /// <summary>
    /// A parallel batch is all-or-nothing: one unknown, disabled, privileged or malformed call rejects
    /// the batch before anything runs, so a batch can never smuggle an approval past the gate.
    /// </summary>
    private string? ValidateParallelCalls(
        IReadOnlyList<AgentToolCall> calls,
        AgentRun run,
        AgentOptions settings,
        out IReadOnlyList<(IAgentTool Tool, IReadOnlyDictionary<string, string> Arguments)> batch)
    {
        batch = [];
        if (calls.Count is 0 or > AgentDecisionParser.MaxParallelCalls)
            return $"A parallel batch needs between 1 and {AgentDecisionParser.MaxParallelCalls} calls.";

        var validated = new List<(IAgentTool, IReadOnlyDictionary<string, string>)>(calls.Count);
        foreach (var call in calls)
        {
            var tool = tools.Find(call.Tool);
            if (tool is null) return $"Unknown tool '{call.Tool}' in the batch.";
            if (!IsAllowed(settings, run, tool.Descriptor.Name))
                return $"Tool '{tool.Descriptor.Name}' is disabled for this environment or by the active playbook.";
            if (tool.Descriptor.RequiresApproval)
                return $"Tool '{tool.Descriptor.Name}' requires approval and cannot run in a parallel batch.";

            var missing = tool.Descriptor.Parameters
                .Where(parameter => parameter.Required &&
                                    (!call.Arguments.TryGetValue(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value)))
                .Select(parameter => parameter.Name)
                .ToArray();
            if (missing.Length > 0)
                return $"Missing required argument(s) for '{tool.Descriptor.Name}': {string.Join(", ", missing)}.";

            validated.Add((tool, call.Arguments));
        }

        batch = validated;
        return null;
    }

    /// <summary>
    /// Runs read-only calls concurrently but records them in request order, so the trajectory stays
    /// deterministic and the dense sequence never races.
    /// </summary>
    private async Task<int?> ExecuteParallelAsync(
        AgentRun run, string userId, AccessScope scope,
        IReadOnlyList<(IAgentTool Tool, IReadOnlyDictionary<string, string> Arguments)> batch,
        int sequence, List<AgentStep> steps, CancellationToken ct)
    {
        if (!await HeartbeatAsync(run, scope, ct))
            return null;

        var outcomes = await Task.WhenAll(batch.Select(async item =>
        {
            using var activity = AgentTelemetry.ActivitySource.StartActivity("agent.tool");
            activity?.SetTag("agent.tool.name", item.Tool.Descriptor.Name);
            var startedAt = clock.GetUtcNow();
            ToolResult result;
            try
            {
                result = await WithHeartbeatAsync(run, scope, () => item.Tool.InvokeAsync(item.Arguments,
                    new ToolInvocationContext(scope.TenantId, userId, scope, run.Id,
                        UserDisplayName: run.CreatedByDisplayName), ct), ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Parallel tool {Tool} failed for run {RunId}: {ErrorType}",
                    item.Tool.Descriptor.Name, run.Id, ex.GetType().Name);
                result = ToolResult.Fail($"The tool '{item.Tool.Descriptor.Name}' failed. Try another approach.");
            }

            var outcome = result.Succeeded ? "succeeded" : "failed";
            activity?.SetTag("agent.tool.outcome", outcome);
            AgentTelemetry.ToolCalls.Add(1, new TagList
            {
                { "tool", item.Tool.Descriptor.Name },
                { "outcome", outcome }
            });
            AgentTelemetry.ToolDuration.Record((clock.GetUtcNow() - startedAt).TotalSeconds,
                new KeyValuePair<string, object?>("tool", item.Tool.Descriptor.Name));
            return (item.Tool, item.Arguments, Observation: Truncate(result.Observation, options.Value.MaxObservationChars));
        }));

        // A cancel or recovery during the batch wins: record nothing and stop the loop.
        if (!await HeartbeatAsync(run, scope, ct))
            return null;

        foreach (var outcome in outcomes)
        {
            await AppendAsync(run, ++sequence, AgentStepKind.ToolCall,
                $"Calling {outcome.Tool.Descriptor.Name} in a parallel batch.",
                outcome.Tool.Descriptor.Name, Serialize(outcome.Arguments), null, steps, ct);
            await AppendAsync(run, ++sequence, AgentStepKind.Observation, outcome.Observation,
                outcome.Tool.Descriptor.Name, null, outcome.Observation, steps, ct);
        }
        return sequence;
    }

    /// <summary>
    /// A bounded nested loop with only the specialist's read-only tools. It cannot approve, cannot
    /// delegate again and cannot call anything outside its own catalog, so the parent stays the only
    /// place privilege is decided.
    /// </summary>
    private async Task<(int Sequence, int Decisions, string Answer, string? Error, bool Stopped)> RunSubAgentAsync(
        AgentRun run, string userId, AccessScope scope, SubAgentDescriptor specialist, string task,
        int decisions, int sequence, List<AgentStep> steps, CancellationToken ct)
    {
        var settings = options.Value;
        var available = specialist.Tools
            .Select(name => tools.Find(name))
            .Where(tool => tool is not null)
            .Cast<IAgentTool>()
            .Where(tool => !tool.Descriptor.RequiresApproval && IsAllowed(settings, run, tool.Descriptor.Name))
            .ToArray();

        if (available.Length == 0)
            return (sequence, 0, "No read-only tool is available to this specialist.", "specialist_unavailable", false);

        var system = AgentPromptBuilder.BuildSubAgentSystemPrompt(
            specialist, available.Select(tool => tool.Descriptor).ToArray(), Prompts.SubAgent.Text);
        var transcript = new List<string>();
        var used = 0;

        while (used < SubAgentMaxSteps)
        {
            if (decisions + used >= run.MaxSteps)
                return (sequence, used, "The specialist ran out of budget before answering.",
                    "step_budget_exhausted", false);

            // A specialist turn can take the full model timeout, and several run after the parent's
            // last heartbeat. Extending the lease here keeps a live delegation from looking abandoned.
            if (!await HeartbeatAsync(run, scope, ct))
                return (sequence, used, "The run is no longer running.", "run_interrupted", true);

            AgentModelResponse response;
            try
            {
                response = await WithHeartbeatAsync(run, scope, () => model.CompleteAsync(new AgentModelRequest(
                    system, AgentPromptBuilder.BuildSubAgentUserPrompt(task, transcript)), ct), ct);
                AgentTelemetry.ModelCalls.Add(1, new KeyValuePair<string, object?>("outcome", "ok"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AgentTelemetry.ModelCalls.Add(1, new KeyValuePair<string, object?>("outcome", "error"));
                logger.LogWarning("Specialist {Agent} model call failed for run {RunId}: {ErrorType}",
                    specialist.Name, run.Id, ex.GetType().Name);
                return (sequence, used, "The specialist's model call failed.", "model_unavailable", false);
            }
            used++;

            var decision = AgentDecisionParser.Parse(response.Text);
            if (decision.Kind == AgentDecisionKind.Answer)
                return (sequence, used, Truncate(decision.Answer!.Trim(), settings.MaxObservationChars), null, false);

            if (decision.Kind != AgentDecisionKind.Tool)
            {
                const string rejected = "Specialists may only make a single read-only tool call or answer.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail,
                    $"{specialist.Name} rejected an action: {rejected}", specialist.Name, null, null, steps, ct);
                transcript.Add($"rejected: {rejected}");
                continue;
            }

            var tool = available.FirstOrDefault(candidate =>
                string.Equals(candidate.Descriptor.Name, decision.Tool, StringComparison.OrdinalIgnoreCase));
            if (tool is null)
            {
                var error = $"Tool '{decision.Tool}' is not available to {specialist.Name}.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, error,
                    decision.Tool, null, null, steps, ct);
                transcript.Add($"rejected: {error}");
                continue;
            }

            var arguments = decision.Arguments ?? new Dictionary<string, string>();
            var missing = tool.Descriptor.Parameters
                .Where(parameter => parameter.Required &&
                                    (!arguments.TryGetValue(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value)))
                .Select(parameter => parameter.Name)
                .ToArray();
            if (missing.Length > 0)
            {
                var error = $"Missing required argument(s): {string.Join(", ", missing)}.";
                await AppendAsync(run, ++sequence, AgentStepKind.Guardrail, error,
                    tool.Descriptor.Name, Serialize(arguments), null, steps, ct);
                transcript.Add($"rejected: {error}");
                continue;
            }

            // The tool call can be slow as well; refresh the lease before starting it.
            if (!await HeartbeatAsync(run, scope, ct))
                return (sequence, used, "The run is no longer running.", "run_interrupted", true);

            await AppendAsync(run, ++sequence, AgentStepKind.ToolCall,
                $"Calling {tool.Descriptor.Name} for {specialist.Name}.",
                tool.Descriptor.Name, Serialize(arguments), null, steps, ct);

            ToolResult result;
            try
            {
                result = await WithHeartbeatAsync(run, scope, () => tool.InvokeAsync(arguments,
                    new ToolInvocationContext(scope.TenantId, userId, scope, run.Id,
                        UserDisplayName: run.CreatedByDisplayName), ct), ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Specialist tool {Tool} failed for run {RunId}: {ErrorType}",
                    tool.Descriptor.Name, run.Id, ex.GetType().Name);
                result = ToolResult.Fail($"The tool '{tool.Descriptor.Name}' failed. Try another approach.");
            }

            AgentTelemetry.ToolCalls.Add(1, new TagList
            {
                { "tool", tool.Descriptor.Name },
                { "outcome", result.Succeeded ? "succeeded" : "failed" }
            });
            if (!await HeartbeatAsync(run, scope, ct))
                return (sequence, used, "The run is no longer running.", "run_interrupted", true);
            var observation = Truncate(result.Observation, settings.MaxObservationChars);
            await AppendAsync(run, ++sequence, AgentStepKind.Observation, observation,
                tool.Descriptor.Name, null, observation, steps, ct);
            transcript.Add($"{tool.Descriptor.Name} -> {Truncate(observation, 600)}");
        }

        return (sequence, used, "The specialist reached its step budget without an answer.",
            "specialist_budget_exhausted", false);
    }

    private IReadOnlyList<ToolDescriptor> ToolCatalog(AgentOptions settings, AgentRun run) =>
        tools.List().Where(descriptor => IsAllowed(settings, run, descriptor.Name)).ToArray();

    private static bool IsAllowed(AgentOptions settings, AgentRun run, string name) =>
        ToolPolicy.IsAllowed(settings, name) &&
        (run.Playbook is null || run.Playbook.AllowedTools.Contains(name, StringComparer.OrdinalIgnoreCase));

    /// <summary>Required evidence sources must be observed before a privileged client write.</summary>
    private static string? MissingPlaybookEvidence(AgentRun run, List<AgentStep> steps)
    {
        if (run.Playbook is null) return null;
        var missing = run.Playbook.RequiredEvidenceSources
            .Where(source => !steps.Any(step => step.Kind == AgentStepKind.Observation &&
                string.Equals(step.ToolName, source, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (missing.Length == 0) return null;
        return $"The active playbook requires evidence from {string.Join(", ", missing)} before a privileged action or final answer.";
    }

    /// <summary>
    /// A playbook run may claim completion only after required evidence was observed, and after any
    /// privileged action it must record every configured read-only verification observation. The
    /// model cannot talk its way around a missing check.
    /// </summary>
    private static string? ValidatePlaybookAnswer(AgentRun run, List<AgentStep> steps)
    {
        if (run.Playbook is null) return null;
        var evidence = MissingPlaybookEvidence(run, steps);
        if (evidence is not null) return evidence;

        var lastAction = steps.Where(step => step.Kind == AgentStepKind.ActionOutcome)
            .Select(step => step.Sequence).DefaultIfEmpty(0).Max();
        if (lastAction == 0) return null;

        var missing = run.Playbook.VerificationSteps
            .Where(step => !steps.Any(candidate =>
                candidate.Kind == AgentStepKind.Observation &&
                candidate.Sequence > lastAction &&
                string.Equals(candidate.ToolName, step.Tool, StringComparison.OrdinalIgnoreCase)))
            .Select(step => step.Tool)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missing.Length == 0) return null;
        return $"The active playbook requires post-action verification evidence from {string.Join(", ", missing)} before the run may claim recovery or complete.";
    }

    /// <summary>
    /// Emits one observation per driving call (start or resume). Outcome and failure reason are the
    /// only labels; the run id, tenant and goal never reach a metric.
    /// </summary>
    private void RecordExecution(AgentRun run, DateTimeOffset startedAt)
    {
        var outcome = run.Status switch
        {
            AgentRunStatus.Completed => "completed",
            AgentRunStatus.WaitingForApproval => "waiting_for_approval",
            AgentRunStatus.Failed => "failed",
            AgentRunStatus.Cancelled => "cancelled",
            _ => "running"
        };
        var tags = new TagList
        {
            { "outcome", outcome },
            { "reason", run.FailureReason ?? "none" }
        };
        AgentTelemetry.RunsFinished.Add(1, tags);
        AgentTelemetry.ExecutionDuration.Record((clock.GetUtcNow() - startedAt).TotalSeconds, tags);
        AgentTelemetry.RunSteps.Record(run.StepsUsed, tags);
    }

    private static void RecordGuardrail(string reason) =>
        AgentTelemetry.Guardrails.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>
    /// Refreshes the run lease from inside a slow stretch (a specialist turn or a tool call). False
    /// means the run was cancelled or recovered elsewhere, so nothing further may execute.
    /// </summary>
    private Task<bool> HeartbeatAsync(AgentRun run, AccessScope scope, CancellationToken ct) =>
        runs.TouchRunningAsync(run.Id, scope.TenantId, clock.GetUtcNow(), ct);

    /// <summary>
    /// Keeps the run lease fresh while a model or tool call takes longer than the lease window. A
    /// healthy operation is not failed by the recovery sweep only because it is still running.
    /// </summary>
    private async Task<T> WithHeartbeatAsync<T>(
        AgentRun run, AccessScope scope, Func<Task<T>> operation, CancellationToken ct)
    {
        var lease = TimeSpan.FromSeconds(Math.Max(1, options.Value.RunLeaseSeconds));
        var interval = TimeSpan.FromMilliseconds(Math.Max(50, lease.TotalMilliseconds / 3));
        using var beatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var beat = HeartbeatLoopAsync(run, scope, interval, beatCts.Token);
        try
        {
            return await operation();
        }
        finally
        {
            beatCts.Cancel();
            try { await beat; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task HeartbeatLoopAsync(AgentRun run, AccessScope scope, TimeSpan interval, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct);
                try { await HeartbeatAsync(run, scope, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failed lease refresh must not fault the running operation; the next loop
                    // or the post-operation heartbeat decides whether the run may continue.
                    logger.LogDebug("Heartbeat failed for run {RunId}: {ErrorType}", run.Id, ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task<AgentRun> FailAsync(AgentRun run, string reason, int decisions, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var failed = run with
        {
            Status = AgentRunStatus.Failed,
            FailureReason = reason,
            StepsUsed = decisions,
            UpdatedAt = now,
            CompletedAt = now
        };
        // Conditional: a cancel or recovery that already ended the run keeps its terminal state.
        if (!await runs.TryFailAsync(run.Id, run.TenantId, AgentRunStatus.Running,
                decisions, reason, now, now, ct))
            return await runs.GetRunAsync(run.Id, run.TenantId, ct) ?? run;
        logger.LogInformation("Agent run {RunId} stopped: {Reason}", run.Id, reason);
        return failed;
    }

    private async Task AppendAsync(
        AgentRun run, int sequence, AgentStepKind kind, string summary,
        string? toolName, string? arguments, string? result, List<AgentStep> steps, CancellationToken ct)
    {
        var step = new AgentStep(Guid.NewGuid(), run.Id, sequence, kind, summary,
            toolName, arguments, result, clock.GetUtcNow());
        await runs.AppendStepAsync(step, ct);
        steps.Add(step);
    }

    internal static string HashArguments(IReadOnlyDictionary<string, string> arguments)
    {
        var canonical = string.Join("\n", arguments
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key.ToLowerInvariant()}={pair.Value}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static string Serialize(IReadOnlyDictionary<string, string> arguments) =>
        JsonSerializer.Serialize(arguments.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(pair => pair.Key, pair => pair.Value));

    private static IReadOnlyDictionary<string, string> DeserializeArguments(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private static string Truncate(string value, int maxChars) =>
        value.Length <= maxChars ? value : string.Concat(value.AsSpan(0, maxChars), "…");
}
