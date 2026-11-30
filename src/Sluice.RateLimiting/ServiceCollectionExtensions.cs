using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sluice.RateLimiting.Stores;
using Sluice.RateLimiting.Tenants;
using StackExchange.Redis;

namespace Sluice.RateLimiting;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the tenant resolver, limiter and the store chosen by <see cref="RateLimitingOptions.Store"/>.
    /// The host binds <see cref="RateLimitingOptions"/> (and, for Redis, registers an
    /// <see cref="IConnectionMultiplexer"/>).
    /// </summary>
    /// <remarks>
    /// With <see cref="StoreKind.Redis"/> the store is a <see cref="ResilientRateLimitStore"/>:
    /// Redis first, then the configured <see cref="StoreFailureMode"/> when Redis fails.
    /// </remarks>
    public static IServiceCollection AddTenantRateLimiting(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITenantResolver, ConfigTenantResolver>();
        services.TryAddSingleton<InMemoryRateLimitStore>();
        services.TryAddSingleton<IRateLimitStore>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<RateLimitingOptions>>().Value;
            var time = sp.GetRequiredService<TimeProvider>();
            var local = sp.GetRequiredService<InMemoryRateLimitStore>();

            if (options.Store != StoreKind.Redis)
                return local;

            var redis = new RedisRateLimitStore(sp.GetRequiredService<IConnectionMultiplexer>(), time, options.RedisKeyPrefix);
            return new ResilientRateLimitStore(
                redis, local, options.Resilience, time, sp.GetRequiredService<ILogger<ResilientRateLimitStore>>());
        });
        services.TryAddSingleton<TenantRateLimiter>();
        return services;
    }
}
