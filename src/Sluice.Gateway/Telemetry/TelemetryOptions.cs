namespace Sluice.Gateway.Telemetry;

/// <summary>Bound from <c>Telemetry</c>.</summary>
public sealed class TelemetryOptions
{
    public const string SectionName = "Telemetry";

    /// <summary>Name shown on the dashboard and attached to exported telemetry. Defaults to the machine name.</summary>
    public string? InstanceName { get; set; }

    /// <summary>Serve the live dashboard at <c>/dashboard</c> and its SignalR hub at <c>/hubs/stats</c>.</summary>
    public bool DashboardEnabled { get; set; } = true;

    /// <summary>Expose Prometheus metrics at <c>/metrics</c>.</summary>
    public bool PrometheusEnabled { get; set; } = true;

    /// <summary>How often the dashboard is pushed a new snapshot.</summary>
    public TimeSpan DashboardInterval { get; set; } = TimeSpan.FromSeconds(1);

    public string ResolvedInstanceName => string.IsNullOrWhiteSpace(InstanceName) ? Environment.MachineName : InstanceName;
}
