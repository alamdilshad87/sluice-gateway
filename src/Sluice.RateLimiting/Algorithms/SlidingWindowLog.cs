namespace Sluice.RateLimiting.Algorithms;

/// <summary>
/// Pure sliding-window-log math shared by the in-memory store (and mirrored by the Redis Lua script).
/// Keeps the timestamps of admitted requests; a request is admitted when fewer than
/// <c>Limit</c> timestamps fall inside <c>(now - Window, now]</c>.
/// </summary>
public static class SlidingWindowLog
{
    public sealed class State
    {
        public Queue<long> Entries { get; } = new();
        public long NewestMs { get; set; }
    }

    public static RateLimitDecision Acquire(State state, RateLimitRule rule, long nowMs)
    {
        long windowMs = (long)rule.Window.TotalMilliseconds;
        var log = state.Entries;

        while (log.Count > 0 && log.Peek() <= nowMs - windowMs)
            log.Dequeue();

        bool allowed = log.Count < rule.Limit;
        if (allowed)
        {
            log.Enqueue(nowMs);
            state.NewestMs = nowMs;
        }

        // The newest entry is the last to expire, so the window is fully clear at newest + window.
        var resetAfter = log.Count == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(state.NewestMs + windowMs - nowMs);
        // A slot frees up when the oldest entry leaves the window.
        var retryAfter = allowed ? TimeSpan.Zero : TimeSpan.FromMilliseconds(log.Peek() + windowMs - nowMs);

        return new RateLimitDecision(allowed, rule.Limit, Math.Max(0, rule.Limit - log.Count), resetAfter, retryAfter);
    }
}
