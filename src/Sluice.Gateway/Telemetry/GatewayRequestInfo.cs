using Sluice.RateLimiting;
using Sluice.RateLimiting.Tenants;

namespace Sluice.Gateway.Telemetry;

/// <summary>What the rate limiter decided for a request.</summary>
public enum RequestOutcome
{
    /// <summary>Route has rate limiting disabled.</summary>
    Unlimited,

    /// <summary>Within limits; forwarded to the backend.</summary>
    Allowed,

    /// <summary>Over the limit; answered 429.</summary>
    Rejected,

    /// <summary>Shared store down and policy is FailClosed; answered 503.</summary>
    FailClosed,

    /// <summary>Missing or unknown API key; answered 401.</summary>
    Unauthorized,
}

/// <summary>
/// Per-request scratchpad (an HttpContext feature): the rate-limit middleware fills it in,
/// the telemetry middleware reads it once the response is done.
/// </summary>
public sealed class GatewayRequestInfo
{
    public Tenant? Tenant { get; set; }
    public RequestOutcome Outcome { get; set; } = RequestOutcome.Unlimited;
    public RateLimitDecision? Decision { get; set; }

    /// <summary>Time spent asking the store (a Redis round trip, or a local lock).</summary>
    public TimeSpan CheckDuration { get; set; }
}
