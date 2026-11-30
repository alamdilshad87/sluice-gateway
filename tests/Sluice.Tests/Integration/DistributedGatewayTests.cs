using System.Net;
using Sluice.Tests.Infrastructure;

namespace Sluice.Tests.Integration;

/// <summary>
/// The point of the project: several gateway instances behind a load balancer must enforce ONE
/// limit per tenant. Three real gateway hosts share a real Redis; requests are spread round-robin.
/// The in-memory comparison shows why a shared store is needed at all.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class DistributedGatewayTests
{
    private const string FreeKey = "free-key-123"; // Free plan: 10 requests per minute
    private const int Instances = 3;

    private readonly RedisFixture _redis;

    public DistributedGatewayTests(RedisFixture redis) => _redis = redis;

    private static async Task<GatewayFactory[]> StartGateways(Dictionary<string, string?> settings)
    {
        var gateways = new GatewayFactory[Instances];
        for (int i = 0; i < Instances; i++)
        {
            var gateway = new GatewayFactory();
            foreach (var (k, v) in settings) gateway.Settings[k] = v;
            gateway.Settings["Telemetry:InstanceName"] = $"gateway-{i + 1}";
            await ((IAsyncLifetime)gateway).InitializeAsync();
            gateways[i] = gateway;
        }
        return gateways;
    }

    private static async Task DisposeAll(GatewayFactory[] gateways)
    {
        foreach (var g in gateways) await ((IAsyncLifetime)g).DisposeAsync();
    }

    /// <summary>Sends <paramref name="total"/> requests round-robin across the instances; returns how many got 200.</summary>
    private static async Task<int> SendRoundRobin(GatewayFactory[] gateways, string path, int total)
    {
        var clients = gateways.Select(g =>
        {
            var c = g.CreateClient();
            c.DefaultRequestHeaders.Add("X-Api-Key", FreeKey);
            return c;
        }).ToArray();

        int ok = 0;
        for (int i = 0; i < total; i++)
        {
            var response = await clients[i % clients.Length].GetAsync(path);
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.TooManyRequests, $"unexpected {response.StatusCode}");
            if (response.StatusCode == HttpStatusCode.OK) ok++;
        }
        return ok;
    }

    [SkippableTheory]
    [InlineData("/api/hello")]      // token bucket
    [InlineData("/reports/daily")]  // sliding window
    public async Task Three_instances_sharing_Redis_enforce_one_cluster_wide_limit(string path)
    {
        DockerAvailability.SkipIfUnavailable();
        var gateways = await StartGateways(new()
        {
            ["RateLimiting:Store"] = "Redis",
            ["RateLimiting:RedisKeyPrefix"] = $"dist-{Guid.NewGuid():N}",
            ["ConnectionStrings:Redis"] = _redis.ConnectionString,
        });
        try
        {
            int allowed = await SendRoundRobin(gateways, path, total: 30);
            Assert.Equal(10, allowed);
        }
        finally
        {
            await DisposeAll(gateways);
        }
    }

    [Fact]
    public async Task Without_a_shared_store_each_instance_allows_the_full_limit()
    {
        // Baseline: in-memory limiting multiplies the tenant's limit by the number of instances.
        var gateways = await StartGateways(new() { ["RateLimiting:Store"] = "InMemory" });
        try
        {
            int allowed = await SendRoundRobin(gateways, "/api/hello", total: 30);
            Assert.Equal(10 * Instances, allowed);
        }
        finally
        {
            await DisposeAll(gateways);
        }
    }

    [SkippableFact]
    public async Task Rate_limit_headers_agree_across_instances()
    {
        DockerAvailability.SkipIfUnavailable();
        var gateways = await StartGateways(new()
        {
            ["RateLimiting:Store"] = "Redis",
            ["RateLimiting:RedisKeyPrefix"] = $"dist-{Guid.NewGuid():N}",
            ["ConnectionStrings:Redis"] = _redis.ConnectionString,
        });
        try
        {
            var remaining = new List<string>();
            for (int i = 0; i < 6; i++)
            {
                var client = gateways[i % Instances].CreateClient();
                client.DefaultRequestHeaders.Add("X-Api-Key", FreeKey);
                var response = await client.GetAsync("/reports/daily");
                remaining.Add(response.Headers.GetValues("X-RateLimit-Remaining").Single());
            }

            // One shared counter: 9, 8, 7... no matter which instance answered.
            Assert.Equal(["9", "8", "7", "6", "5", "4"], remaining);
        }
        finally
        {
            await DisposeAll(gateways);
        }
    }
}
