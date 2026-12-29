using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Worker;

/// <summary>
/// Applies transactional outbox messages to Qdrant with bounded exponential backoff and
/// jitter. A failed ACL update is retried; PostgreSQL remains authoritative in the meantime.
/// </summary>
public sealed class OutboxWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkerOptions> workerOptions,
    TimeProvider clock,
    ILogger<OutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var worker = workerOptions.Value;
        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, worker.PollIntervalSeconds));
        var batchSize = Math.Max(1, worker.OutboxBatchSize);
        var maxAttempts = Math.Max(1, worker.OutboxMaxAttempts);

        await SafeDelay(TimeSpan.FromSeconds(3), stoppingToken);
        logger.LogInformation("Outbox worker started with poll interval {PollIntervalSeconds}s", pollInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                IReadOnlyList<OutboxMessage> messages;
                await using (var scope = scopeFactory.CreateAsyncScope())
                {
                    var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                    messages = await store.ClaimAsync(batchSize, stoppingToken);
                }

                if (messages.Count == 0)
                {
                    await SafeDelay(pollInterval, stoppingToken);
                    continue;
                }

                foreach (var message in messages)
                {
                    await using var messageScope = scopeFactory.CreateAsyncScope();
                    var store = messageScope.ServiceProvider.GetRequiredService<IOutboxStore>();
                    var dispatcher = messageScope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                    try
                    {
                        await dispatcher.DispatchAsync(message, stoppingToken);
                        await store.MarkProcessedAsync(message.Id, stoppingToken);
                        RagTelemetry.OutboxMessages.Add(1,
                            new KeyValuePair<string, object?>("outcome", "processed"),
                            new KeyValuePair<string, object?>("type", message.Type.ToString()));
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var attempt = message.Attempts + 1;
                        var delay = attempt >= maxAttempts
                            ? TimeSpan.FromHours(1)
                            : TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(attempt, 8)))) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));
                        var error = $"{ex.GetType().Name}: {ex.Message}";
                        var nextAttemptAt = clock.GetUtcNow() + delay;
                        await store.MarkFailedAsync(message.Id, error, nextAttemptAt, stoppingToken);
                        RagTelemetry.OutboxMessages.Add(1,
                            new KeyValuePair<string, object?>("outcome", "failed"),
                            new KeyValuePair<string, object?>("type", message.Type.ToString()));
                        if (attempt >= maxAttempts)
                            logger.LogWarning(
                                "Outbox message {MessageId} ({MessageType}) reached max attempts {MaxAttempts}; " +
                                "no dead-letter queue is configured, so it keeps retrying hourly",
                                message.Id, message.Type, maxAttempts);
                        logger.LogError(ex,
                            "Outbox message {MessageId} ({MessageType}) failed on attempt {Attempt}; next retry at {NextAttemptAt}",
                            message.Id, message.Type, attempt, nextAttemptAt);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox loop failed; retrying after {PollIntervalSeconds}s", pollInterval.TotalSeconds);
                await SafeDelay(pollInterval, stoppingToken);
            }
        }
    }

    private static async Task SafeDelay(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
