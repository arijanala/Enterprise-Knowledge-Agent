namespace KnowledgeAgent.Api.RateLimiting;

/// <summary>One fixed-window increment and the time until that window resets.</summary>
public readonly record struct RateLimitCount(long Count, TimeSpan RetryAfter);

/// <summary>
/// The shared counter behind the rate limiter. It stays behind an interface so the decision logic
/// can be tested without a Redis server.
/// </summary>
public interface IRateLimitCounter
{
    Task<RateLimitCount> IncrementAsync(string key, int permits, TimeSpan window, CancellationToken ct);
}
