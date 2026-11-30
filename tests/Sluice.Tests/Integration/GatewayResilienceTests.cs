using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Stores;
using Sluice.Tests.Stores;

namespace Sluice.Tests.Integration;

/// <summary>
/// Phase 2 behaviour through the real gateway. Its own class (and so its own factory and backend),
/// because tripping the backend circuit would break the other integration tests.
/// </summary>
public class GatewayResilienceTests : IClassFixture<GatewayFactory>
{
    private const string ProKey = "pro-key-456";
    private readonly GatewayFactory _factory;

    public GatewayResilienceTests(GatewayFactory factory) => _factory = factory;

    private static HttpClient WithKey(HttpClient client)
    {
        client.DefaultRequestHeaders.Add("X-Api-Key", ProKey);
        return client;
    }

    [Fact]
    public async Task Health_endpoint_reports_each_check_as_json()
    {
        var response = await _factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Healthy", json.RootElement.GetProperty("status").GetString());
        var checks = json.RootElement.GetProperty("checks");
        Assert.Equal("Healthy", checks.GetProperty("rate-limit-store").GetProperty("status").GetString());
        Assert.Equal("Healthy", checks.GetProperty("backends").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Liveness_endpoint_only_checks_the_process()
    {
        var response = await _factory.CreateClient().GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = json.RootElement.GetProperty("checks").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(["self"], names);
    }

    [Fact]
    public async Task Failing_backend_trips_the_circuit_and_gateway_fails_fast()
    {
        var client = WithKey(_factory.CreateClient());

        // appsettings: MinimumThroughput 10, FailureRatio 0.5. YARP's active health probe shares the
        // destination's circuit and counts as one sampled call, so the circuit may open after 9 or 10 failures.
        HttpResponseMessage response = null!;
        for (int i = 0; i < 11; i++)
        {
            response = await client.GetAsync("/api/fail");
            if (response.StatusCode != HttpStatusCode.InternalServerError) break;
        }

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(15), response.Headers.RetryAfter?.Delta);
        Assert.InRange(_factory.BackendFailCalls, 9, 10);

        // While open, the backend is not called at all.
        int reached = _factory.BackendFailCalls;
        for (int i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/fail")).StatusCode);
        Assert.Equal(reached, _factory.BackendFailCalls);

        // After the break the circuit is half-open and admits ONE trial call. Advancing the clock also
        // fires YARP's active health probe, which shares the circuit and may take that trial slot
        // first; until it completes, other calls still fail fast. So wait for the circuit to close.
        _factory.Time.Advance(TimeSpan.FromSeconds(15));
        HttpStatusCode status = default;
        for (int attempt = 0; attempt < 50 && status != HttpStatusCode.OK; attempt++)
        {
            status = (await client.GetAsync("/api/hello")).StatusCode;
            if (status != HttpStatusCode.OK) await Task.Delay(100);
        }
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Theory]
    [InlineData(StoreFailureMode.FallbackToLocal, HttpStatusCode.OK)]
    [InlineData(StoreFailureMode.FailOpen, HttpStatusCode.OK)]
    [InlineData(StoreFailureMode.FailClosed, HttpStatusCode.ServiceUnavailable)]
    public async Task Redis_outage_follows_the_configured_failure_mode(StoreFailureMode mode, HttpStatusCode expected)
    {
        var redis = new ControllableStore { Mode = ControllableStore.Behaviour.Throw };
        using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IRateLimitStore>();
            services.AddSingleton<IRateLimitStore>(sp => new ResilientRateLimitStore(
                redis,
                new InMemoryRateLimitStore(_factory.Time),
                new RedisResilienceOptions { FailureMode = mode },
                _factory.Time,
                NullLogger<ResilientRateLimitStore>.Instance));
        }));

        var response = await WithKey(factory.CreateClient()).GetAsync("/reports/daily");

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(1, redis.Calls);
        if (expected == HttpStatusCode.ServiceUnavailable)
            Assert.True(response.Headers.Contains("Retry-After"));
    }
}
