using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace KnowledgeAgent.Api.RateLimiting;

/// <summary>
/// Builds one limiter per partition. With Redis configured the window is shared by every replica;
/// without it (host mode, tests) the limiter is process-local, exactly as before.
/// </summary>
public sealed class RateLimitFactory
{
    private readonly IRateLimitCounter? _counter;
    private readonly ILogger<RateLimitFactory> _logger;

    public RateLimitFactory(IConnectionMultiplexer? redis, ILogger<RateLimitFactory> logger)
    {
        _logger = logger;
        _counter = redis is null ? null : new RedisRateLimitCounter(redis.GetDatabase());
    }

    public RateLimiter Create(string policy, string partitionKey, int permitLimit, TimeSpan window)
    {
        // The local limiter also backs the distributed one, so a store outage falls back to the
        // per-replica behavior instead of removing the limit.
        var fallback = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = window,
            QueueLimit = 0,
            AutoReplenishment = true
        });
        return _counter is null
            ? fallback
            : new DistributedRateLimiter(policy, partitionKey, permitLimit, window, _counter, fallback, _logger);
    }
}
