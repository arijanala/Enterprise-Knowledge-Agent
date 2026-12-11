using StackExchange.Redis;

namespace KnowledgeAgent.Api.RateLimiting;

/// <summary>
/// Fixed-window counter in Redis. Increment and expiry happen in one script, so two replicas cannot
/// both start a window or read a half-updated count.
/// </summary>
public sealed class RedisRateLimitCounter(IDatabase database) : IRateLimitCounter
{
    private static readonly LuaScript Increment = LuaScript.Prepare("""
        local current = redis.call('INCRBY', @key, @permits)
        if current == tonumber(@permits) then
            redis.call('PEXPIRE', @key, @windowMs)
        end
        return { current, redis.call('PTTL', @key) }
        """);

    public async Task<RateLimitCount> IncrementAsync(string key, int permits, TimeSpan window, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = (RedisResult[]?)await database.ScriptEvaluateAsync(Increment, new
        {
            key = (RedisKey)key,
            permits,
            windowMs = (long)window.TotalMilliseconds
        });
        if (result is not { Length: 2 })
            throw new InvalidOperationException("The rate limit script returned an unexpected result.");

        var count = (long)result[0];
        var ttlMilliseconds = (long)result[1];
        var retryAfter = ttlMilliseconds > 0 ? TimeSpan.FromMilliseconds(ttlMilliseconds) : window;
        return new RateLimitCount(count, retryAfter);
    }
}
