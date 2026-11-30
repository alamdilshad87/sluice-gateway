using System.Collections.Frozen;
using Microsoft.Extensions.Options;

namespace Sluice.RateLimiting.Tenants;

/// <summary>
/// Resolves tenants from <see cref="RateLimitingOptions.Tenants"/>. The lookup table is rebuilt
/// whenever configuration reloads, so tenants and plans can change without a restart.
/// </summary>
public sealed class ConfigTenantResolver : ITenantResolver, IDisposable
{
    private readonly IDisposable? _subscription;
    private volatile FrozenDictionary<string, Tenant> _byKey;

    public ConfigTenantResolver(IOptionsMonitor<RateLimitingOptions> options)
    {
        _byKey = Build(options.CurrentValue);
        _subscription = options.OnChange(o => _byKey = Build(o));
    }

    public Tenant? Resolve(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && _byKey.TryGetValue(apiKey, out var tenant) ? tenant : null;

    internal static FrozenDictionary<string, Tenant> Build(RateLimitingOptions options)
    {
        var map = new Dictionary<string, Tenant>(StringComparer.Ordinal);
        foreach (var t in options.Tenants)
        {
            if (string.IsNullOrWhiteSpace(t.ApiKey) || string.IsNullOrWhiteSpace(t.Id))
                throw new InvalidOperationException("Every tenant needs a non-empty Id and ApiKey.");
            if (!options.Plans.TryGetValue(t.Plan, out var plan))
                throw new InvalidOperationException($"Tenant '{t.Id}' uses unknown plan '{t.Plan}'.");
            if (!map.TryAdd(t.ApiKey, new Tenant(t.Id, t.Plan, plan.Limit, plan.Window)))
                throw new InvalidOperationException($"Duplicate API key for tenant '{t.Id}'.");
        }
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public void Dispose() => _subscription?.Dispose();
}
