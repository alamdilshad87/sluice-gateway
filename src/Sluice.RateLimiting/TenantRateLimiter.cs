using Sluice.RateLimiting.Tenants;

namespace Sluice.RateLimiting;

/// <summary>
/// Turns (tenant, route, algorithm) into a store key and rule. Limits are per tenant per route,
/// so a noisy tenant on one route cannot starve its own traffic on another.
/// </summary>
public sealed class TenantRateLimiter
{
    private readonly IRateLimitStore _store;

    public TenantRateLimiter(IRateLimitStore store) => _store = store;

    public ValueTask<RateLimitDecision> AcquireAsync(
        Tenant tenant, string routeId, RateLimitAlgorithm algorithm, CancellationToken cancellationToken = default)
    {
        var rule = new RateLimitRule(algorithm, tenant.Limit, tenant.Window);
        return _store.AcquireAsync($"{tenant.Id}:{routeId}", rule, cancellationToken);
    }
}
