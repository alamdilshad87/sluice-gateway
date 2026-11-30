namespace Sluice.RateLimiting;

/// <summary>The algorithm used to decide whether a request is admitted.</summary>
public enum RateLimitAlgorithm
{
    /// <summary>
    /// Bucket holds up to <c>Limit</c> tokens and refills continuously at <c>Limit / Window</c>.
    /// Allows short bursts up to the bucket size.
    /// </summary>
    TokenBucket,

    /// <summary>
    /// Sliding-window log: at most <c>Limit</c> requests in any rolling <c>Window</c>.
    /// Exact, no boundary bursts, memory is O(Limit) per key.
    /// </summary>
    SlidingWindow,
}
