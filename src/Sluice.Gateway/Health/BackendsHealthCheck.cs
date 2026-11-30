using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yarp.ReverseProxy;

namespace Sluice.Gateway.Health;

/// <summary>
/// Summarises YARP's own view of backend health (fed by its active and passive health checks).
/// A cluster with no available destinations is Degraded: the gateway is up, but those routes fail.
/// </summary>
public sealed class BackendsHealthCheck : IHealthCheck
{
    private readonly IProxyStateLookup _proxyState;

    public BackendsHealthCheck(IProxyStateLookup proxyState) => _proxyState = proxyState;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>();
        var down = new List<string>();

        foreach (var cluster in _proxyState.GetClusters())
        {
            var state = cluster.DestinationsState;
            int available = state.AvailableDestinations.Count;
            data[cluster.ClusterId] = $"{available}/{state.AllDestinations.Count} available";
            if (available == 0) down.Add(cluster.ClusterId);
        }

        return Task.FromResult(down.Count == 0
            ? HealthCheckResult.Healthy("All clusters have available destinations.", data)
            : HealthCheckResult.Degraded($"No available destinations in: {string.Join(", ", down)}.", data: data));
    }
}
