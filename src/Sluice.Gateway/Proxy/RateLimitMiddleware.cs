using Microsoft.Extensions.Options;
using Sluice.Gateway.Telemetry;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Tenants;

namespace Sluice.Gateway.Proxy;

/// <summary>
/// Runs inside the YARP proxy pipeline (after a route is matched, before forwarding):
/// resolves the tenant from <c>X-Api-Key</c>, applies the route's algorithm and the tenant's
/// plan limit, and either short-circuits with 401/429 or lets the request through.
/// </summary>
public sealed class RateLimitMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RateLimitMiddleware> _logger;

    public RateLimitMiddleware(RequestDelegate next, ILogger<RateLimitMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        ITenantResolver tenants,
        TenantRateLimiter limiter,
        IOptionsMonitor<RateLimitingOptions> options,
        TimeProvider time)
    {
        // Filled in for the telemetry middleware (which runs first); standalone use still works.
        var info = context.Features.Get<GatewayRequestInfo>() ?? new GatewayRequestInfo();
        var route = context.GetReverseProxyFeature().Route.Config;
        var metadata = route.Metadata;

        if (IsDisabled(metadata))
        {
            await _next(context);
            return;
        }

        var tenant = tenants.Resolve(context.Request.Headers[RateLimitHeaders.ApiKey].ToString());
        if (tenant is null)
        {
            info.Outcome = RequestOutcome.Unauthorized;
            await Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Missing or invalid API key",
                detail: $"Send a valid key in the {RateLimitHeaders.ApiKey} header.").ExecuteAsync(context);
            return;
        }

        var algorithm = ResolveAlgorithm(metadata, options.CurrentValue.DefaultAlgorithm);
        long checkStart = time.GetTimestamp();
        var decision = await limiter.AcquireAsync(tenant, route.RouteId, algorithm, context.RequestAborted);
        info.CheckDuration = time.GetElapsedTime(checkStart);
        info.Tenant = tenant;
        info.Decision = decision;

        var headers = context.Response.Headers;
        headers[RateLimitHeaders.Limit] = RateLimitHeaders.Number(decision.Limit);
        headers[RateLimitHeaders.Remaining] = RateLimitHeaders.Number(decision.Remaining);
        headers[RateLimitHeaders.Reset] = RateLimitHeaders.Seconds(decision.ResetAfter);

        if (decision.Source == DecisionSource.FailClosed)
        {
            info.Outcome = RequestOutcome.FailClosed;
            headers[RateLimitHeaders.RetryAfter] = RateLimitHeaders.Seconds(decision.RetryAfter);
            await Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Rate limiter unavailable",
                detail: "The shared rate-limit store is unreachable and the gateway is configured to fail closed.")
                .ExecuteAsync(context);
            return;
        }

        if (!decision.Allowed)
        {
            info.Outcome = RequestOutcome.Rejected;
            var retryAfter = RateLimitHeaders.Seconds(decision.RetryAfter);
            headers[RateLimitHeaders.RetryAfter] = retryAfter;
            _logger.LogDebug("Rejected {Tenant} on {Route} ({Algorithm})", tenant.Id, route.RouteId, algorithm);
            await Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Rate limit exceeded",
                detail: $"Plan {tenant.Plan} allows {decision.Limit} requests per {tenant.Window}. Retry after {retryAfter}s.")
                .ExecuteAsync(context);
            return;
        }

        info.Outcome = RequestOutcome.Allowed;
        await _next(context);
    }

    private static bool IsDisabled(IReadOnlyDictionary<string, string>? metadata) =>
        metadata is not null
        && metadata.TryGetValue(RateLimitHeaders.EnabledMetadata, out var value)
        && bool.TryParse(value, out var enabled)
        && !enabled;

    private static RateLimitAlgorithm ResolveAlgorithm(IReadOnlyDictionary<string, string>? metadata, RateLimitAlgorithm fallback) =>
        metadata is not null
        && metadata.TryGetValue(RateLimitHeaders.AlgorithmMetadata, out var value)
        && Enum.TryParse<RateLimitAlgorithm>(value, ignoreCase: true, out var parsed)
            ? parsed
            : fallback;
}
