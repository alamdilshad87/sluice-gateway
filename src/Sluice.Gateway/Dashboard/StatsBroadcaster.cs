using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Sluice.Gateway.Telemetry;

namespace Sluice.Gateway.Dashboard;

/// <summary>Pushes a snapshot to every connected dashboard once per interval (skipped when nobody is connected).</summary>
public sealed class StatsBroadcaster : BackgroundService
{
    private readonly IHubContext<StatsHub> _hub;
    private readonly StatsSnapshotProvider _snapshots;
    private readonly DashboardConnections _connections;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly ILogger<StatsBroadcaster> _logger;

    public StatsBroadcaster(
        IHubContext<StatsHub> hub,
        StatsSnapshotProvider snapshots,
        DashboardConnections connections,
        TimeProvider time,
        IOptions<TelemetryOptions> options,
        ILogger<StatsBroadcaster> logger)
    {
        _hub = hub;
        _snapshots = snapshots;
        _connections = connections;
        _time = time;
        _interval = options.Value.DashboardInterval;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (_connections.Count == 0) continue;
                try
                {
                    await _hub.Clients.All.SendAsync("stats", _snapshots.Current(), stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to push dashboard stats.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }
}
