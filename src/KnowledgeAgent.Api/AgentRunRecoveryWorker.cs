using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Api;

/// <summary>
/// Sweeps stale runs on the API host, where runs execute. Running on every replica is safe because
/// the store transitions each run conditionally.
/// </summary>
public sealed class AgentRunRecoveryWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<AgentOptions> options,
    TimeProvider clock,
    ILogger<AgentRunRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.RecoveryIntervalSeconds);

        // A short delay lets startup finish, including migrations, before the first sweep.
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var recovery = scope.ServiceProvider.GetRequiredService<IAgentRunRecovery>();
                var count = await recovery.RecoverStaleAsync(stoppingToken);
                if (count > 0)
                    logger.LogWarning("Agent run recovery sweep failed {Count} stale run(s)", count);

                var expired = await recovery.ExpireStaleApprovalsAsync(stoppingToken);
                if (expired > 0)
                    logger.LogWarning("Approval expiry sweep expired {Count} stale approval(s)", expired);

                var backlog = await scope.ServiceProvider.GetRequiredService<IAgentRunStore>()
                    .GetBacklogAsync(clock.GetUtcNow(), stoppingToken);
                AgentTelemetry.Backlog.Update(backlog);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Agent run recovery sweep failed; retrying after {IntervalSeconds}s",
                    interval.TotalSeconds);
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
