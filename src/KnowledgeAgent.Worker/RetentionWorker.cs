using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Worker;

/// <summary>
/// Applies the configured audit-retention window. Document storage is owned by the document
/// lifecycle and is intentionally not touched here.
/// </summary>
public sealed class RetentionWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<RetentionOptions> options,
    TimeProvider clock,
    ILogger<RetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retention = options.Value;
        var interval = TimeSpan.FromMinutes(Math.Max(5, retention.PurgeIntervalMinutes));
        var firstRun = TimeSpan.FromMinutes(1);

        try { await Task.Delay(firstRun, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var now = clock.GetUtcNow();
                var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();

                if (retention.AuditDays > 0)
                    await audit.PurgeAsync(now.AddDays(-retention.AuditDays), stoppingToken);

                if (retention.RunDays > 0)
                {
                    var runs = scope.ServiceProvider.GetRequiredService<IAgentRunStore>();
                    var removed = await runs.PurgeFinishedAsync(now.AddDays(-retention.RunDays), stoppingToken);
                    if (removed > 0)
                        logger.LogInformation("Retention purge removed {RunCount} finished agent run(s)", removed);
                }

                logger.LogInformation("Retention purge completed (audit {AuditDays}d, runs {RunDays}d)",
                    retention.AuditDays, retention.RunDays);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Retention purge failed; retrying after {IntervalMinutes} minutes", interval.TotalMinutes);
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
