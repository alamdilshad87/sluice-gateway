using Yarp.ReverseProxy.Model;

namespace Sluice.Gateway.Telemetry;

/// <summary>
/// Outermost step of the proxy pipeline: times the whole request (including 401/429 answers)
/// and records it once the response is complete.
/// </summary>
public sealed class TelemetryMiddleware
{
    private readonly RequestDelegate _next;

    public TelemetryMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context, GatewayMetrics metrics, TimeProvider time)
    {
        long start = time.GetTimestamp();
        var info = new GatewayRequestInfo();
        context.Features.Set(info);

        try
        {
            await _next(context);
        }
        finally
        {
            var routeId = context.GetReverseProxyFeature().Route.Config.RouteId;
            metrics.RecordRequest(info, routeId, context.Response.StatusCode, time.GetElapsedTime(start));
        }
    }
}
