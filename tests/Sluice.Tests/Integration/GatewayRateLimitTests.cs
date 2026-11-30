using System.Net;

namespace Sluice.Tests.Integration;

/// <summary>
/// End-to-end through YARP using the tenants and routes from the gateway's appsettings.json
/// (Free plan = 10 requests/minute; /api = token bucket, /reports = sliding window).
/// Each test uses its own route or tenant so shared factory state doesn't leak between tests.
/// </summary>
public class GatewayRateLimitTests : IClassFixture<GatewayFactory>
{
    private const string FreeKey = "free-key-123";
    private const string ProKey = "pro-key-456";
    private const string EnterpriseKey = "enterprise-key-789";

    private readonly GatewayFactory _factory;

    public GatewayRateLimitTests(GatewayFactory factory) => _factory = factory;

    private HttpClient Client(string? apiKey)
    {
        var client = _factory.CreateClient();
        if (apiKey is not null) client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    [Fact]
    public async Task Missing_api_key_is_401()
    {
        var response = await Client(null).GetAsync("/api/hello");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_api_key_is_401()
    {
        var response = await Client("not-a-key").GetAsync("/api/hello");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Allowed_request_is_proxied_with_rate_limit_headers()
    {
        var response = await Client(ProKey).GetAsync("/api/hello");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/api/hello", await response.Content.ReadAsStringAsync());
        Assert.Equal("100", Header(response, "X-RateLimit-Limit"));
        Assert.Equal("99", Header(response, "X-RateLimit-Remaining"));
        Assert.NotNull(Header(response, "X-RateLimit-Reset"));
    }

    [Fact]
    public async Task Free_plan_is_rejected_with_429_and_retry_after_on_sliding_window_route()
    {
        var client = Client(FreeKey);
        for (int i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/reports/daily")).StatusCode);

        var rejected = await client.GetAsync("/reports/daily");

        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("0", Header(rejected, "X-RateLimit-Remaining"));
        Assert.Equal("60", Header(rejected, "Retry-After"));
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Token_bucket_route_recovers_as_time_passes()
    {
        var client = Client(EnterpriseKey);
        HttpResponseMessage last = null!;
        for (int i = 0; i < 1001; i++) last = await client.GetAsync("/api/items/1");
        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);

        // 1000 tokens/minute = one token every 60 ms.
        _factory.Time.Advance(TimeSpan.FromMilliseconds(60));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/items/1")).StatusCode);
    }

    [Fact]
    public async Task Routes_with_rate_limiting_disabled_need_no_key()
    {
        var response = await Client(null).GetAsync("/public/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("X-RateLimit-Limit"));
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.Single() : null;
}
