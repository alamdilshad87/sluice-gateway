namespace Sluice.RateLimiting;

/// <summary>A concrete limit to enforce for one key.</summary>
/// <param name="Algorithm">Which algorithm to evaluate.</param>
/// <param name="Limit">Permits per window (token bucket: capacity, refilled once per window).</param>
/// <param name="Window">The window length.</param>
public sealed record RateLimitRule(RateLimitAlgorithm Algorithm, int Limit, TimeSpan Window)
{
    public void Validate()
    {
        if (Limit <= 0) throw new ArgumentOutOfRangeException(nameof(Limit), Limit, "Limit must be positive.");
        if (Window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Window), Window, "Window must be positive.");
    }
}
