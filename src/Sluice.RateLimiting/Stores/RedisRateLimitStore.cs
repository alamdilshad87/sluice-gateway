using StackExchange.Redis;

namespace Sluice.RateLimiting.Stores;

/// <summary>
/// Distributed store: every gateway instance shares counters in Redis. Each algorithm runs as a
/// single Lua script, so the read-check-update is atomic on the Redis server (no races between
/// instances, one round trip per request).
/// </summary>
/// <remarks>
/// "Now" comes from the gateway's <see cref="TimeProvider"/> (testable with a fake clock).
/// Gateway hosts should therefore keep their clocks NTP-synced; skew of a few ms is harmless.
/// </remarks>
public sealed class RedisRateLimitStore : IRateLimitStore
{
    // KEYS[1] = bucket hash; ARGV = capacity, window_ms, now_ms
    // Returns { allowed(0/1), remaining, reset_ms, retry_ms }
    internal const string TokenBucketScript = """
        local capacity  = tonumber(ARGV[1])
        local window_ms = tonumber(ARGV[2])
        local now       = tonumber(ARGV[3])
        local rate      = capacity / window_ms

        local state  = redis.call('HMGET', KEYS[1], 'tokens', 'ts')
        local tokens = tonumber(state[1])
        local ts     = tonumber(state[2])

        if tokens == nil then
          tokens = capacity
          ts = now
        elseif now > ts then
          tokens = math.min(capacity, tokens + (now - ts) * rate)
          ts = now
        end

        local allowed = 0
        if tokens >= 1 then
          tokens = tokens - 1
          allowed = 1
        end

        local reset_ms = math.ceil((capacity - tokens) / rate)
        local retry_ms = 0
        if allowed == 0 then
          retry_ms = math.ceil((1 - tokens) / rate)
        end

        redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'ts', tostring(ts))
        redis.call('PEXPIRE', KEYS[1], reset_ms + 1000)
        return { allowed, math.floor(tokens), reset_ms, retry_ms }
        """;

    // KEYS[1] = sorted set of admitted-request timestamps; ARGV = limit, window_ms, now_ms, unique member
    // Returns { allowed(0/1), remaining, reset_ms, retry_ms }
    internal const string SlidingWindowScript = """
        local limit     = tonumber(ARGV[1])
        local window_ms = tonumber(ARGV[2])
        local now       = tonumber(ARGV[3])

        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now - window_ms)
        local count = redis.call('ZCARD', KEYS[1])

        local allowed = 0
        if count < limit then
          redis.call('ZADD', KEYS[1], now, ARGV[4])
          count = count + 1
          allowed = 1
        end

        local reset_ms = 0
        local retry_ms = 0
        if count > 0 then
          local newest = redis.call('ZRANGE', KEYS[1], -1, -1, 'WITHSCORES')
          reset_ms = tonumber(newest[2]) + window_ms - now
          if allowed == 0 then
            local oldest = redis.call('ZRANGE', KEYS[1], 0, 0, 'WITHSCORES')
            retry_ms = tonumber(oldest[2]) + window_ms - now
          end
          redis.call('PEXPIRE', KEYS[1], window_ms)
        end

        return { allowed, limit - count, reset_ms, retry_ms }
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly TimeProvider _time;
    private readonly string _keyPrefix;

    public RedisRateLimitStore(IConnectionMultiplexer redis, TimeProvider time, string keyPrefix = "rl")
    {
        _redis = redis;
        _time = time;
        _keyPrefix = keyPrefix;
    }

    public async ValueTask<RateLimitDecision> AcquireAsync(string key, RateLimitRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        rule.Validate();

        long nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        long windowMs = (long)rule.Window.TotalMilliseconds;
        var db = _redis.GetDatabase();

        // Hash tag {..} keeps all keys of one tenant/route on the same Redis Cluster slot.
        RedisResult result = rule.Algorithm switch
        {
            RateLimitAlgorithm.TokenBucket => await db.ScriptEvaluateAsync(
                TokenBucketScript,
                [(RedisKey)$"{_keyPrefix}:{{{key}}}:tb"],
                [rule.Limit, windowMs, nowMs]).ConfigureAwait(false),
            RateLimitAlgorithm.SlidingWindow => await db.ScriptEvaluateAsync(
                SlidingWindowScript,
                [(RedisKey)$"{_keyPrefix}:{{{key}}}:sw"],
                [rule.Limit, windowMs, nowMs, $"{nowMs}-{Guid.NewGuid():N}"]).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule.Algorithm, "Unknown algorithm."),
        };

        var values = (RedisResult[])result!;
        return new RateLimitDecision(
            Allowed: (long)values[0] == 1,
            Limit: rule.Limit,
            Remaining: (int)Math.Max(0, (long)values[1]),
            ResetAfter: TimeSpan.FromMilliseconds((long)values[2]),
            RetryAfter: TimeSpan.FromMilliseconds((long)values[3]));
    }
}
