using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Worker;

/// <summary>
/// Claims Pending documents with FOR UPDATE SKIP LOCKED, processes them with bounded
/// parallelism, and requeues stale or transiently failed work. Failures are persisted on the
/// document row and retried up to Ingestion:MaxAttempts.
/// </summary>
public sealed class IngestionWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkerOptions> workerOptions,
    IOptions<IngestionOptions> ingestionOptions,
    TimeProvider clock,
    ILogger<IngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var worker = workerOptions.Value;
        var ingestion = ingestionOptions.Value;
        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, worker.PollIntervalSeconds));
        var lease = TimeSpan.FromSeconds(Math.Max(60, ingestion.ProcessingLeaseSeconds));
        var retryDelay = TimeSpan.FromSeconds(Math.Max(1, ingestion.RetryDelaySeconds));
        var parallelism = Math.Max(1, Math.Min(worker.BatchSize, 8));

        await SafeDelay(TimeSpan.FromSeconds(2), stoppingToken);
        logger.LogInformation("Ingestion worker started with poll interval {PollIntervalSeconds}s and parallelism {Parallelism}", pollInterval.TotalSeconds, parallelism);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = clock.GetUtcNow();
                IReadOnlyList<DocumentRecord> documents;
                await using (var scope = scopeFactory.CreateAsyncScope())
                {
                    var repository = scope.ServiceProvider.GetRequiredService<IDocumentRepository>();
                    await repository.RequeueStaleProcessingAsync(now - lease, stoppingToken);
                    await repository.RequeueFailedAsync(now - retryDelay, ingestion.MaxAttempts, stoppingToken);
                    documents = await repository.ClaimPendingAsync(worker.BatchSize, stoppingToken);
                }

                if (documents.Count == 0)
                {
                    await SafeDelay(pollInterval, stoppingToken);
                    continue;
                }

                await Parallel.ForEachAsync(documents, new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = stoppingToken
                }, async (document, token) =>
                {
                    await using var documentScope = scopeFactory.CreateAsyncScope();
                    var handler = documentScope.ServiceProvider.GetRequiredService<DocumentIngestionHandler>();
                    try
                    {
                        await handler.IngestAsync(document, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex,
                            "Ingestion failed for document {DocumentId} on attempt {Attempt} of {MaxAttempts}",
                            document.Id, document.Attempts, ingestion.MaxAttempts);
                        if (document.Attempts >= ingestion.MaxAttempts)
                            logger.LogWarning(
                                "Document {DocumentId} reached ingestion max attempts {MaxAttempts}; " +
                                "it stays Failed and will not be retried automatically",
                                document.Id, ingestion.MaxAttempts);
                    }
                });
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Ingestion loop failed; retrying after {PollIntervalSeconds}s", pollInterval.TotalSeconds);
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
