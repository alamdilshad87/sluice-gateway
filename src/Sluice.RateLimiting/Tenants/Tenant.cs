namespace Sluice.RateLimiting.Tenants;

/// <summary>A resolved API client and the plan limit that applies to it.</summary>
public sealed record Tenant(string Id, string Plan, int Limit, TimeSpan Window);
