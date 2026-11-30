using System.Globalization;

namespace Sluice.Gateway.Proxy;

internal static class RateLimitHeaders
{
    public const string ApiKey = "X-Api-Key";
    public const string Limit = "X-RateLimit-Limit";
    public const string Remaining = "X-RateLimit-Remaining";
    public const string Reset = "X-RateLimit-Reset";
    public const string RetryAfter = "Retry-After";

    /// <summary>Route metadata key that selects the algorithm (<c>TokenBucket</c> / <c>SlidingWindow</c>).</summary>
    public const string AlgorithmMetadata = "RateLimitAlgorithm";

    /// <summary>Route metadata key; set to <c>false</c> to skip auth and limiting for a route.</summary>
    public const string EnabledMetadata = "RateLimitEnabled";

    /// <summary>Header values are whole seconds, rounded up so clients never retry too early.</summary>
    public static string Seconds(TimeSpan value) =>
        ((long)Math.Ceiling(Math.Max(0, value.TotalSeconds))).ToString(CultureInfo.InvariantCulture);

    public static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
