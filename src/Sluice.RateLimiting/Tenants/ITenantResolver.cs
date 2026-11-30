namespace Sluice.RateLimiting.Tenants;

public interface ITenantResolver
{
    /// <summary>Returns the tenant for an API key, or <c>null</c> if the key is unknown.</summary>
    Tenant? Resolve(string? apiKey);
}
