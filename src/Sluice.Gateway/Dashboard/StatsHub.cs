using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Sluice.Gateway.Telemetry;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Stores;

namespace Sluice.Gateway.Dashboard;

/// <summary>
/// SignalR hub for the dashboard. Clients receive a <c>stats</c> message every second and can call
/// <see cref="GetSnapshot"/> for an immediate one on connect.
/// </summary>
public sealed class StatsHub : Hub
{
    private readonly StatsSnapshotProvider _snapshots;
    private readonly DashboardConnections _connections;

    public StatsHub(StatsSnapshotProvider snapshots, DashboardConnections connections)
    {
        _snapshots = snapshots;
        _connections = connections;
    }

    public LiveStatsSnapshot GetSnapshot() => _snapshots.Current();

    public override Task OnConnectedAsync()
    {
        _connections.Increment();
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _connections.Decrement();
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary>Counts open dashboard connections so the broadcaster can idle when nobody is watching.</summary>
public sealed class DashboardConnections
{
    private int _count;
    public int Count => Volatile.Read(ref _count);
    public void Increment() => Interlocked.Increment(ref _count);
    public void Decrement() => Interlocked.Decrement(ref _count);
}

/// <summary>Builds a snapshot, labelled with this instance and the current store state.</summary>
public sealed class StatsSnapshotProvider
{
    private readonly LiveStats _stats;
    private readonly IRateLimitStore _store;
    private readonly string _instance;

    public StatsSnapshotProvider(LiveStats stats, IRateLimitStore store, IOptions<TelemetryOptions> options)
    {
        _stats = stats;
        _store = store;
        _instance = options.Value.ResolvedInstanceName;
    }

    public LiveStatsSnapshot Current() => _stats.Snapshot(_instance, DescribeStore());

    private string DescribeStore() => _store switch
    {
        ResilientRateLimitStore { IsPrimaryAvailable: true } => "Redis",
        ResilientRateLimitStore r => r.FailureMode switch
        {
            StoreFailureMode.FailOpen => "Redis down: fail open",
            StoreFailureMode.FailClosed => "Redis down: fail closed",
            _ => "Redis down: local fallback",
        },
        _ => "In-memory",
    };
}
