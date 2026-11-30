using Microsoft.Extensions.Time.Testing;
using Sluice.Gateway.Telemetry;

namespace Sluice.Tests.Telemetry;

public class LiveStatsTests
{
    private readonly FakeTimeProvider _time = new(); // starts exactly on a second boundary
    private readonly LiveStats _stats;

    public LiveStatsTests() => _stats = new LiveStats(_time);

    private LiveStatsSnapshot Snap() => _stats.Snapshot("test", "In-memory");

    [Fact]
    public void Requests_per_second_uses_the_last_completed_second()
    {
        for (int i = 0; i < 3; i++) _stats.Record("a", "Free", RequestOutcome.Allowed, 1);
        _stats.Record("a", "Free", RequestOutcome.Rejected, 1);

        Assert.Equal(0, Snap().RequestsPerSecond); // that second is still in progress

        _time.Advance(TimeSpan.FromSeconds(1));
        var s = Snap();
        Assert.Equal(4, s.RequestsPerSecond);
        Assert.Equal(3, s.AllowedPerSecond);
        Assert.Equal(1, s.RejectedPerSecond);
    }

    [Fact]
    public void Series_covers_59_completed_seconds_ending_with_the_latest()
    {
        _stats.Record("a", "Free", RequestOutcome.Allowed, 1);
        _time.Advance(TimeSpan.FromSeconds(1));

        var s = Snap();

        Assert.Equal(LiveStats.WindowSeconds - 1, s.Series.Count);
        Assert.Equal(1, s.Series[^1].Allowed);
        Assert.All(s.Series.Take(s.Series.Count - 1), p => Assert.Equal(0, p.Allowed + p.Rejected));
    }

    [Fact]
    public void Top_tenants_are_ordered_by_request_count_and_include_rejections()
    {
        for (int i = 0; i < 5; i++) _stats.Record("big", "Enterprise", RequestOutcome.Allowed, 1);
        for (int i = 0; i < 3; i++) _stats.Record("mid", "Pro", RequestOutcome.Rejected, 1);
        _stats.Record("small", "Free", RequestOutcome.Allowed, 1);

        var top = Snap().TopTenants;

        Assert.Equal(["big", "mid", "small"], top.Select(t => t.Tenant));
        Assert.Equal("Pro", top[1].Plan);
        Assert.Equal(3, top[1].Rejected);
    }

    [Fact]
    public void Only_five_tenants_are_reported()
    {
        for (int i = 0; i < 8; i++) _stats.Record($"t{i}", "Free", RequestOutcome.Allowed, 1);
        Assert.Equal(5, Snap().TopTenants.Count);
    }

    [Fact]
    public void Old_traffic_falls_out_of_the_window()
    {
        _stats.Record("a", "Free", RequestOutcome.Allowed, 1);
        _time.Advance(TimeSpan.FromSeconds(LiveStats.WindowSeconds));

        var s = Snap();

        Assert.Empty(s.TopTenants);
        Assert.All(s.Series, p => Assert.Equal(0, p.Allowed));
        Assert.Equal(1, s.TotalRequests); // lifetime totals are kept
    }

    [Fact]
    public void Ring_buffer_slot_is_reset_when_reused()
    {
        _stats.Record("a", "Free", RequestOutcome.Allowed, 1);
        _time.Advance(TimeSpan.FromSeconds(LiveStats.WindowSeconds)); // same slot, new second
        _stats.Record("b", "Free", RequestOutcome.Allowed, 1);

        Assert.Equal(["b"], Snap().TopTenants.Select(t => t.Tenant));
    }

    [Fact]
    public void Latency_percentiles_are_interpolated_from_the_histogram()
    {
        for (int ms = 1; ms <= 100; ms++) _stats.Record("a", "Free", RequestOutcome.Allowed, ms);

        var latency = Snap().LatencyMs;

        Assert.Equal(50, latency.P50);
        Assert.Equal(95, latency.P95);
        Assert.Equal(99, latency.P99);
    }

    [Fact]
    public void Unauthorized_requests_count_as_neither_allowed_nor_rejected()
    {
        _stats.Record("anonymous", "none", RequestOutcome.Unauthorized, 1);
        _time.Advance(TimeSpan.FromSeconds(1));

        var s = Snap();
        Assert.Equal(1, s.RequestsPerSecond);
        Assert.Equal(0, s.AllowedPerSecond + s.RejectedPerSecond);
        Assert.Equal(1, s.Series[^1].Unauthorized);
    }
}
