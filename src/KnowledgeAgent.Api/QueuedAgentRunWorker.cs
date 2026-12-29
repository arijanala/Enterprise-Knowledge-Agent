using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Api;

/// <summary>
/// Drains the durable run queue. The worker is deliberately simple: claim one run, execute it with
/// the caller's persisted ACL snapshot, then look again. A run that crashes mid-execution is failed
/// by the recovery sweep rather than retried blindly, so a privileged action never runs twice.
/// </summary>
public sealed class QueuedAgentRunWorker(
    IServiceScopeFactory scopes,
    IOptions<AgentOptions> options,
    ILogger<QueuedAgentRunWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.QueueRuns) return;

        var poll = TimeSpan.FromSeconds(Math.Clamp(options.Value.QueuePollSeconds, 1, 30));
        logger.LogInformation("Queued agent run worker started; polling every {PollSeconds}s", poll.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            var claimed = false;
            try
            {
                using var scope = scopes.CreateScope();
                var queue = scope.ServiceProvider.GetRequiredService<IAgentRunQueue>();
                var runner = scope.ServiceProvider.GetRequiredService<IAgentRunner>();

                var run = await queue.ClaimNextAsync(stoppingToken);
                if (run is not null)
                {
                    claimed = true;
                    logger.LogInformation("Executing queued agent run {RunId}", run.Id);
                    // The queue claim already moved the run Queued -> Running atomically; the
                    // worker owns that claim and continues it without a second resume transition.
                    await runner.ExecuteClaimedAsync(run, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // The run is already running; the recovery sweep fails it if this host cannot
                // finish it. Log the type only: a message could carry tool arguments.
                logger.LogError("Queued agent run execution failed: {ErrorType}", ex.GetType().Name);
            }

            if (!claimed)
            {
                try { await Task.Delay(poll, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
