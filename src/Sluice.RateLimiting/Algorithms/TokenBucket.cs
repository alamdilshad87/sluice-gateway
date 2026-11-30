namespace Sluice.RateLimiting.Algorithms;

/// <summary>
/// Pure token-bucket math shared by the in-memory store (and mirrored by the Redis Lua script),
/// so both stores behave identically.
/// </summary>
public static class TokenBucket
{
    public struct State
    {
        public double Tokens;
        public long LastRefillMs;
    }

    public static RateLimitDecision Acquire(ref State state, bool isNew, RateLimitRule rule, long nowMs)
    {
        double capacity = rule.Limit;
        double windowMs = rule.Window.TotalMilliseconds;
        double ratePerMs = capacity / windowMs;

        if (isNew)
        {
            state.Tokens = capacity;
            state.LastRefillMs = nowMs;
        }
        else if (nowMs > state.LastRefillMs)
        {
            state.Tokens = Math.Min(capacity, state.Tokens + (nowMs - state.LastRefillMs) * ratePerMs);
            state.LastRefillMs = nowMs;
        }

        bool allowed = state.Tokens >= 1.0;
        if (allowed) state.Tokens -= 1.0;

        var resetAfter = TimeSpan.FromMilliseconds(Math.Ceiling((capacity - state.Tokens) / ratePerMs));
        var retryAfter = allowed
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Ceiling((1.0 - state.Tokens) / ratePerMs));

        return new RateLimitDecision(allowed, rule.Limit, (int)Math.Floor(state.Tokens), resetAfter, retryAfter);
    }
}
