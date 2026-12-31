using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// Fails runs whose host disappeared mid-run. Runs execute inline, so a crash leaves a row
/// <see cref="AgentRunStatus.Running"/> forever; after the lease expires the sweep marks it failed
/// and writes one audit event per recovered run.
/// </summary>
public interface IAgentRunRecovery
{
    Task<int> RecoverStaleAsync(CancellationToken ct);

    /// <summary>
    /// Expires approvals that outlived <see cref="AgentOptions.ApprovalExpiryHours"/> and fails the
    /// runs still waiting on them, so neither the inbox nor a run row can stay pending forever.
    /// </summary>
    Task<int> ExpireStaleApprovalsAsync(CancellationToken ct);
}

public sealed class AgentRunRecovery(
    IAgentRunStore runs,
    IAuditLog audit,
    IOptions<AgentOptions> options,
    TimeProvider clock,
    ILogger<AgentRunRecovery> logger,
    IToolRegistry? tools = null) : IAgentRunRecovery
{
    /// <summary>Failure reason used for runs that stopped making progress; fits the 64-char column.</summary>
    public const string InterruptedFailureReason = "run_interrupted";

    /// <summary>Failure reason used for runs whose approval expired; fits the 64-char column.</summary>
    public const string ApprovalExpiredFailureReason = ApprovalPolicy.ExpiredFailureReason;

    private const int MaxExpiryBatch = 500;

    public async Task<int> RecoverStaleAsync(CancellationToken ct)
    {
        var leaseSeconds = options.Value.RunLeaseSeconds;
        var now = clock.GetUtcNow();
        var recovered = await runs.FailStaleRunningAsync(
            now.AddSeconds(-leaseSeconds), InterruptedFailureReason, now, ct);

        foreach (var run in recovered)
        {
            // Identifiers and counts only; the goal, answer and observations stay out of the audit trail.
            await audit.RecordAsync(run.TenantId, "system", "agent.run.recovered", "agent_run",
                run.Id.ToString(), $"No progress for {leaseSeconds} seconds.", null, ct);
            logger.LogWarning("Agent run {RunId} recovered as failed after {LeaseSeconds}s without progress",
                run.Id, leaseSeconds);
        }

        if (recovered.Count > 0) AgentTelemetry.RunsRecovered.Add(recovered.Count);

        // A crash after dispatch can leave a DispatchStarted action on a terminal run. Reconcile
        // those records read-only and conclude them as OutcomeUnknown; never send the write again.
        var orphaned = await runs.ListOrphanedDispatchedActionsAsync(200, ct);
        foreach (var action in orphaned)
            await RecoverOrphanedActionAsync(action, ct);

        return recovered.Count;
    }

    private async Task RecoverOrphanedActionAsync(ActionRecord action, CancellationToken ct)
    {
        var run = await runs.GetRunAsync(action.RunId, action.TenantId, ct);
        if (run is null) return;
        var approval = await runs.GetApprovalAsync(action.ApprovalId, action.TenantId, ct);
        var context = new ToolInvocationContext(
            action.TenantId, run.CreatedBy, run.ToAccessScope(), run.Id, action.OperationId,
            run.CreatedByDisplayName);
        var reconciliation = await ActionReconciliationRunner.ReconcileAsync(
            tools, action, context, clock, logger, ct);
        var now = clock.GetUtcNow();
        const string detail =
            "The worker stopped after dispatch started and before a result was recorded. Recovery did not " +
            "resend the write and only attempted safe read-only reconciliation.";

        // Conditional transition: two recovery sweeps cannot both conclude the same action.
        if (!await runs.TryCompleteActionAsync(
                action.Id, action.TenantId, ActionExecutionState.OutcomeUnknown, detail, reconciliation, now, ct))
            return;

        var concluded = action with
        {
            State = ActionExecutionState.OutcomeUnknown,
            ResultSummary = detail,
            Reconciliation = reconciliation,
            CompletedAt = now,
            UpdatedAt = now
        };
        var summary = ActionOutcomeFormatter.Format(
            concluded, approval?.DecidedBy ?? "an administrator", null, null);
        var sequence = await runs.MaxStepSequenceAsync(run.Id, ct) + 1;
        await runs.TryAppendStepAsync(new AgentStep(Guid.NewGuid(), run.Id, sequence,
            AgentStepKind.ActionOutcome, summary, action.ToolName, null, detail, now), ct);

        await audit.RecordAsync(action.TenantId, "system", "agent.action.recovered", "agent_run",
            run.Id.ToString(),
            $"tool={action.ToolName};operation={action.Id};state=OutcomeUnknown;reconciliation_state_observed={reconciliation.StateObserved}",
            null, ct);
        logger.LogWarning(
            "Action {ActionId} for tool {Tool} on run {RunId} recovered as outcome unknown; the write was not redispatched",
            action.Id, action.ToolName, run.Id);
    }

    public async Task<int> ExpireStaleApprovalsAsync(CancellationToken ct)
    {
        var hours = options.Value.ApprovalExpiryHours;
        if (hours <= 0) return 0;

        var now = clock.GetUtcNow();
        var expired = await runs.ExpireStaleApprovalsAsync(now.AddHours(-hours), now, MaxExpiryBatch, ct);
        foreach (var approval in expired)
        {
            // Record why the run stopped on its own timeline, mirroring the runner's resume path. The
            // run is already failed and the approval retired, but a resume that loaded the trajectory
            // before this sweep can still be appending its own guardrail, so the insert is conditional:
            // losing the race leaves the other step in place rather than failing the sweep.
            var sequence = await runs.MaxStepSequenceAsync(approval.RunId, ct) + 1;
            await runs.TryAppendStepAsync(new AgentStep(Guid.NewGuid(), approval.RunId, sequence,
                AgentStepKind.Guardrail, ApprovalPolicy.ExpiredMessage,
                approval.ToolName, null, null, now), ct);

            // Identifiers and counts only; arguments and observations stay out of the audit trail.
            await audit.RecordAsync(approval.TenantId, "system", "agent.approval.expired", "agent_run",
                approval.RunId.ToString(), $"tool={approval.ToolName};expired_after_hours={hours}", null, ct);
            logger.LogWarning("Approval {ApprovalId} for {Tool} on run {RunId} expired after {Hours}h",
                approval.Id, approval.ToolName, approval.RunId, hours);
        }

        if (expired.Count > 0) AgentTelemetry.ApprovalsExpired.Add(expired.Count);
        return expired.Count;
    }
}
