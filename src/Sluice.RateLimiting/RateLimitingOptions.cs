namespace Sluice.RateLimiting;

/// <summary>Root options, bound from the <c>RateLimiting</c> configuration section.</summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>Which shared store to use: <c>InMemory</c> (single instance) or <c>Redis</c>.</summary>
    public StoreKind Store { get; set; } = StoreKind.InMemory;

    /// <summary>Prefix for every Redis key, so several gateways can share one Redis.</summary>
    public string RedisKeyPrefix { get; set; } = "rl";

    /// <summary>Behaviour when Redis is down or slow (only used when <see cref="Store"/> is Redis).</summary>
    public RedisResilienceOptions Resilience { get; set; } = new();

    /// <summary>Algorithm used when a route does not specify one.</summary>
    public RateLimitAlgorithm DefaultAlgorithm { get; set; } = RateLimitAlgorithm.TokenBucket;

    /// <summary>Plan name → limit. Plan names are case-insensitive.</summary>
    public Dictionary<string, PlanOptions> Plans { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Known API clients.</summary>
    public List<TenantOptions> Tenants { get; set; } = [];
}

public enum StoreKind
{
    InMemory,
    Redis,
}

public sealed class PlanOptions
{
    public int Limit { get; set; }
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

public sealed class TenantOptions
{
    public string Id { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Plan { get; set; } = "Free";
}
