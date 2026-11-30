using Microsoft.Extensions.Options;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Tenants;

namespace Sluice.Tests.Tenants;

public class ConfigTenantResolverTests
{
    private static RateLimitingOptions Options(params TenantOptions[] tenants) => new()
    {
        Plans = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Free"] = new PlanOptions { Limit = 10, Window = TimeSpan.FromMinutes(1) },
            ["Pro"] = new PlanOptions { Limit = 100, Window = TimeSpan.FromMinutes(1) },
        },
        Tenants = [.. tenants],
    };

    private static ConfigTenantResolver Resolver(RateLimitingOptions options) =>
        new(new StaticOptionsMonitor(options));

    [Fact]
    public void Resolves_known_key_with_plan_limits()
    {
        var resolver = Resolver(Options(new TenantOptions { Id = "t1", ApiKey = "key-1", Plan = "pro" }));

        var tenant = resolver.Resolve("key-1");

        Assert.NotNull(tenant);
        Assert.Equal("t1", tenant.Id);
        Assert.Equal(100, tenant.Limit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nope")]
    [InlineData("KEY-1")] // keys are case-sensitive
    public void Unknown_or_missing_keys_resolve_to_null(string? key)
    {
        var resolver = Resolver(Options(new TenantOptions { Id = "t1", ApiKey = "key-1", Plan = "Free" }));
        Assert.Null(resolver.Resolve(key));
    }

    [Fact]
    public void Unknown_plan_fails_fast()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Resolver(Options(new TenantOptions { Id = "t1", ApiKey = "k", Plan = "Platinum" })));
        Assert.Contains("Platinum", ex.Message);
    }

    [Fact]
    public void Duplicate_api_keys_fail_fast()
    {
        Assert.Throws<InvalidOperationException>(() => Resolver(Options(
            new TenantOptions { Id = "a", ApiKey = "same", Plan = "Free" },
            new TenantOptions { Id = "b", ApiKey = "same", Plan = "Free" })));
    }

    private sealed class StaticOptionsMonitor(RateLimitingOptions value) : IOptionsMonitor<RateLimitingOptions>
    {
        public RateLimitingOptions CurrentValue => value;
        public RateLimitingOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<RateLimitingOptions, string?> listener) => null;
    }
}
