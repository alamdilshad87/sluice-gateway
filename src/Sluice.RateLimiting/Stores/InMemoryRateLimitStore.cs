using System.Collections.Concurrent;
using Sluice.RateLimiting.Algorithms;

namespace Sluice.RateLimiting.Stores;

/// <summary>
/// Process-local store. Correct for a single gateway instance; also used as the
/// fallback when Redis is unavailable. Each key is guarded by its own lock.
/// </summary>
public sealed class InMemoryRateLimitStore : IRateLimitStore
{
    private const int SweepEvery = 10_000;

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _callsSinceSweep;

    public InMemoryRateLimitStore(TimeProvider time) => _time = time;

    /// <summary>Number of keys currently tracked (exposed for tests and diagnostics).</summary>
    public int Count => _entries.Count;

    public ValueTask<RateLimitDecision> AcquireAsync(string key, RateLimitRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        rule.Validate();

        long nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        // The algorithm is part of the key so switching a route's algorithm never mixes state.
        string fullKey = $"{key}:{rule.Algorithm}";

        RateLimitDecision decision;
        while (true)
        {
            var entry = _entries.GetOrAdd(fullKey, static (_, a) => new Entry(a), rule.Algorithm);
            lock (entry)
            {
                // Lost a race with Sweep(): this entry is no longer in the map, so fetch the new one.
                if (entry.Removed) continue;

                decision = rule.Algorithm switch
                {
                    RateLimitAlgorithm.TokenBucket => AcquireTokenBucket(entry, rule, nowMs),
                    RateLimitAlgorithm.SlidingWindow => SlidingWindowLog.Acquire(entry.Log!, rule, nowMs),
                    _ => throw new ArgumentOutOfRangeException(nameof(rule), rule.Algorithm, "Unknown algorithm."),
                };
                entry.ExpiresAtMs = nowMs + (long)decision.ResetAfter.TotalMilliseconds;
                break;
            }
        }

        if (Interlocked.Increment(ref _callsSinceSweep) >= SweepEvery)
        {
            Interlocked.Exchange(ref _callsSinceSweep, 0);
            Sweep(nowMs);
        }

        return ValueTask.FromResult(decision);
    }

    private static RateLimitDecision AcquireTokenBucket(Entry entry, RateLimitRule rule, long nowMs)
    {
        bool isNew = !entry.Initialized;
        entry.Initialized = true;
        return TokenBucket.Acquire(ref entry.Bucket, isNew, rule, nowMs);
    }

    /// <summary>Drops keys whose state has fully reset; they are indistinguishable from new keys.</summary>
    internal void Sweep(long nowMs)
    {
        foreach (var (key, entry) in _entries)
        {
            lock (entry)
            {
                if (entry.ExpiresAtMs <= nowMs && _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry)))
                    entry.Removed = true;
            }
        }
    }

    private sealed class Entry
    {
        public Entry(RateLimitAlgorithm algorithm)
        {
            if (algorithm == RateLimitAlgorithm.SlidingWindow) Log = new SlidingWindowLog.State();
        }

        public TokenBucket.State Bucket;
        public bool Initialized;
        public SlidingWindowLog.State? Log;
        public long ExpiresAtMs;
        public bool Removed;
    }
}
