using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Stores;
using StackExchange.Redis;

namespace Sluice.Gateway.Health;

/// <summary>
/// Reports on the rate-limit store. In-memory: always healthy. Redis: pings it; when it is down the
/// gateway still serves traffic under the failure policy, so that is Degraded — except FailClosed,
/// where every request gets 503, which is Unhealthy.
/// </summary>
public sealed class RateLimitStoreHealthCheck : IHealthCheck
{
    private readonly IServiceProvider _services;
    private readonly IOptions<RateLimitingOptions> _options;

    public RateLimitStoreHealthCheck(IServiceProvider services, IOptions<RateLimitingOptions> options)
    {
        _services = services;
        _options = options;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var options = _options.Value;
        if (options.Store != StoreKind.Redis)
            return HealthCheckResult.Healthy("In-memory store (single instance).", new Dictionary<string, object> { ["store"] = "InMemory" });

        var data = new Dictionary<string, object>
        {
            ["store"] = "Redis",
            ["failureMode"] = options.Resilience.FailureMode.ToString(),
        };

        try
        {
            var redis = _services.GetRequiredService<IConnectionMultiplexer>();
            var latency = await redis.GetDatabase().PingAsync()
                .WaitAsync(options.Resilience.OperationTimeout * 4, cancellationToken);
            data["pingMs"] = Math.Round(latency.TotalMilliseconds, 2);

            if (_services.GetRequiredService<IRateLimitStore>() is ResilientRateLimitStore { IsPrimaryAvailable: false })
                return HealthCheckResult.Degraded("Redis answers again; switching back on the next retry.", data: data);

            return HealthCheckResult.Healthy("Redis reachable.", data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var status = options.Resilience.FailureMode == StoreFailureMode.FailClosed
                ? HealthStatus.Unhealthy
                : HealthStatus.Degraded;
            return new HealthCheckResult(status, $"Redis unreachable; requests use {options.Resilience.FailureMode}.", ex, data);
        }
    }
}
