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
    ILogger<AgentRunRecovery> logger) : IAgentRunRecovery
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
        return recovered.Count;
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
