namespace Sluice.RateLimiting;

/// <summary>The outcome of one rate-limit check.</summary>
/// <param name="Allowed">Whether the request may proceed.</param>
/// <param name="Limit">The configured limit (for <c>X-RateLimit-Limit</c>).</param>
/// <param name="Remaining">Permits left after this request (for <c>X-RateLimit-Remaining</c>).</param>
/// <param name="ResetAfter">Time until the limit is fully restored (for <c>X-RateLimit-Reset</c>).</param>
/// <param name="RetryAfter">When rejected: time until the next request could succeed (for <c>Retry-After</c>).</param>
public sealed record RateLimitDecision(
    bool Allowed,
    int Limit,
    int Remaining,
    TimeSpan ResetAfter,
    TimeSpan RetryAfter)
{
    /// <summary>Where the decision came from. Anything other than <see cref="DecisionSource.Store"/> means the shared store was unavailable.</summary>
    public DecisionSource Source { get; init; } = DecisionSource.Store;
}

public enum DecisionSource
{
    /// <summary>The configured store answered normally.</summary>
    Store,

    /// <summary>The shared store failed; this instance's in-memory limiter answered.</summary>
    LocalFallback,

    /// <summary>The shared store failed and the policy is to admit everything.</summary>
    FailOpen,

    /// <summary>The shared store failed and the policy is to reject everything.</summary>
    FailClosed,
}
