namespace Sluice.RateLimiting;

/// <summary>
/// Evaluates a rate-limit rule against shared state. Implementations must make the
/// read-check-update sequence atomic per key (Redis: a Lua script; in-memory: a lock).
/// </summary>
public interface IRateLimitStore
{
    ValueTask<RateLimitDecision> AcquireAsync(string key, RateLimitRule rule, CancellationToken cancellationToken = default);
}
