using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Api.RateLimiting;

/// <summary>
/// A fixed window held in a shared counter, so every API replica draws from the same budget. When
/// the store is unreachable it degrades to the process-local window instead of failing open.
/// </summary>
public sealed class DistributedRateLimiter(
    string policyName,
    string partitionKey,
    int permitLimit,
    TimeSpan window,
    IRateLimitCounter counter,
    RateLimiter fallback,
    ILogger logger) : RateLimiter
{
    private long _lastWarningAt;

    public override TimeSpan? IdleDuration => null;

    public override RateLimiterStatistics? GetStatistics() => null;

    protected override RateLimitLease AttemptAcquireCore(int permitCount) =>
        AcquireAsyncCore(permitCount, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount, CancellationToken cancellationToken) =>
        new(AcquireCoreAsync(permitCount, cancellationToken));

    private async Task<RateLimitLease> AcquireCoreAsync(int permitCount, CancellationToken ct)
    {
        if (permitCount <= 0) return new Lease(true, TimeSpan.Zero);

        try
        {
            var count = await counter.IncrementAsync($"{policyName}:{partitionKey}", permitCount, window, ct);
            return count.Count <= permitLimit
                ? new Lease(true, TimeSpan.Zero)
                : new Lease(false, count.RetryAfter);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep limiting this replica rather than letting an outage open the door, and log once
            // per window instead of once per request.
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastWarningAt) > (long)window.TotalMilliseconds)
            {
                Interlocked.Exchange(ref _lastWarningAt, now);
                logger.LogWarning(
                    "Distributed rate limiting is unavailable ({ErrorType}); {Policy} is limited per process until the store recovers.",
                    ex.GetType().Name, policyName);
            }
            return await fallback.AcquireAsync(permitCount, ct);
        }
    }

    private sealed class Lease(bool acquired, TimeSpan retryAfter) : RateLimitLease
    {
        public override bool IsAcquired => acquired;

        public override IEnumerable<string> MetadataNames =>
            acquired ? [] : [MetadataName.RetryAfter.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (!acquired && metadataName == MetadataName.RetryAfter.Name)
            {
                metadata = retryAfter;
                return true;
            }

            metadata = null;
            return false;
        }
    }
}
