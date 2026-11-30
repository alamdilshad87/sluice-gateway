using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Sluice.Gateway.Telemetry;

namespace Sluice.Tests.Integration;

/// <summary>Phase 3: metrics, Prometheus endpoint, dashboard page and SignalR hub. Own factory, own counters.</summary>
public class GatewayTelemetryTests : IClassFixture<GatewayFactory>
{
    private const string FreeKey = "free-key-123";
    private const string ProKey = "pro-key-456";
    private readonly GatewayFactory _factory;

    public GatewayTelemetryTests(GatewayFactory factory) => _factory = factory;

    private HttpClient Client(string? apiKey = null)
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        if (apiKey is not null) client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    [Fact]
    public async Task Requests_are_counted_per_tenant_and_outcome()
    {
        var client = Client(FreeKey);
        var meterFactory = _factory.Services.GetRequiredService<IMeterFactory>();
        using var requests = new MetricCollector<long>(meterFactory, GatewayMetrics.MeterName, "sluice.requests");
        using var duration = new MetricCollector<double>(meterFactory, GatewayMetrics.MeterName, "sluice.request.duration");

        // Free = 10/min on the sliding-window route: 10 allowed, 2 rejected.
        for (int i = 0; i < 12; i++) await client.GetAsync("/reports/daily");
        await Client().GetAsync("/reports/daily"); // no key

        var byOutcome = requests.GetMeasurementSnapshot()
            .Where(m => (string?)m.Tags["route"] == "reports")
            .GroupBy(m => ((string)m.Tags["tenant"]!, (string)m.Tags["outcome"]!))
            .ToDictionary(g => g.Key, g => g.Sum(m => m.Value));

        Assert.Equal(10, byOutcome[("acme-free", "allowed")]);
        Assert.Equal(2, byOutcome[("acme-free", "rejected")]);
        Assert.Equal(1, byOutcome[("anonymous", "unauthorized")]);
        Assert.Contains(duration.GetMeasurementSnapshot(), m => (string?)m.Tags["tenant"] == "acme-free");
    }

    [Fact]
    public async Task Prometheus_endpoint_exposes_gateway_metrics()
    {
        await Client(ProKey).GetAsync("/api/hello");

        var body = await Client().GetStringAsync("/metrics");

        Assert.Contains("sluice_requests_total", body);
        Assert.Contains("tenant=\"globex-pro\"", body);
        Assert.Contains("sluice_request_duration_seconds_bucket", body);
    }

    [Fact]
    public async Task Dashboard_page_is_served()
    {
        var redirect = await Client().GetAsync("/dashboard");
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);

        var page = await Client().GetStringAsync("/dashboard/index.html");
        Assert.Contains("/hubs/stats", await Client().GetStringAsync("/dashboard/dashboard.js"));
        Assert.Contains("signalr", page);
    }

    [Fact]
    public async Task Hub_returns_a_snapshot_and_pushes_updates()
    {
        await Client(ProKey).GetAsync("/api/items/1");

        var server = _factory.Server;
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "/hubs/stats"), o =>
            {
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
            })
            .Build();

        var pushed = new TaskCompletionSource<LiveStatsSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<LiveStatsSnapshot>("stats", s => pushed.TrySetResult(s));
        await hub.StartAsync();

        var snapshot = await hub.InvokeAsync<LiveStatsSnapshot>("GetSnapshot");
        Assert.Equal("In-memory", snapshot.Store);
        Assert.Contains(snapshot.TopTenants, t => t.Tenant == "globex-pro" && t.Plan == "Pro");

        // The broadcaster ticks on the (fake) clock.
        _factory.Time.Advance(TimeSpan.FromSeconds(1));
        var update = await pushed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(update.TotalRequests >= 1);
    }
}
