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
}
