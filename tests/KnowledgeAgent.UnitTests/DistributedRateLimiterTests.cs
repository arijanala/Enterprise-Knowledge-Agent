using System.Threading.RateLimiting;
using KnowledgeAgent.Api.RateLimiting;
using Microsoft.Extensions.Logging.Abstractions;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// The rate limit must not multiply with the replica count, and a store outage must not remove it.
/// </summary>
public sealed class DistributedRateLimiterTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task TwoReplicasShareOneWindowBudget()
    {
        var counter = new SharedCounter();
        var replicaA = Create("tenant-a:alice", counter);
        var replicaB = Create("tenant-a:alice", counter);

        Assert.True((await replicaA.AcquireAsync()).IsAcquired);
        Assert.True((await replicaB.AcquireAsync()).IsAcquired);

        using var rejected = await replicaA.AcquireAsync();
        Assert.False(rejected.IsAcquired);
        Assert.True(rejected.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter));
        Assert.True((TimeSpan)retryAfter! > TimeSpan.Zero);
    }

    [Fact]
    public async Task AnotherPartitionKeepsItsOwnBudget()
    {
        var counter = new SharedCounter();
        var alice = Create("tenant-a:alice", counter);
        var bob = Create("tenant-a:bob", counter);

        Assert.True((await alice.AcquireAsync()).IsAcquired);
        Assert.True((await alice.AcquireAsync()).IsAcquired);
        Assert.False((await alice.AcquireAsync()).IsAcquired);
        Assert.True((await bob.AcquireAsync()).IsAcquired);
    }

    [Fact]
    public async Task AStoreOutageDegradesToTheLocalWindowInsteadOfFailingOpen()
    {
        var limiter = Create("tenant-a:carol", new FailingCounter());

        Assert.True((await limiter.AcquireAsync()).IsAcquired);
        Assert.True((await limiter.AcquireAsync()).IsAcquired);
        using var rejected = await limiter.AcquireAsync();
        Assert.False(rejected.IsAcquired);
    }

    private static DistributedRateLimiter Create(string partitionKey, IRateLimitCounter counter)
    {
        var fallback = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = 2,
            Window = Window,
            QueueLimit = 0,
            AutoReplenishment = true
        });
        return new DistributedRateLimiter("search", partitionKey, permitLimit: 2, Window, counter, fallback,
            NullLogger.Instance);
    }

    /// <summary>One counter shared by every "replica", like the Redis key the real limiters share.</summary>
    private sealed class SharedCounter : IRateLimitCounter
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, (long Count, DateTimeOffset Expires)> _windows = [];

        public Task<RateLimitCount> IncrementAsync(string key, int permits, TimeSpan window, CancellationToken ct)
        {
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_windows.TryGetValue(key, out var entry) || entry.Expires <= now)
                    entry = (0, now.Add(window));
                entry.Count += permits;
                _windows[key] = entry;
                return Task.FromResult(new RateLimitCount(entry.Count, entry.Expires - now));
            }
        }
    }

    private sealed class FailingCounter : IRateLimitCounter
    {
        public Task<RateLimitCount> IncrementAsync(string key, int permits, TimeSpan window, CancellationToken ct) =>
            throw new InvalidOperationException("redis unavailable");
    }
}
