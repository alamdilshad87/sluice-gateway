using Microsoft.Extensions.Time.Testing;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Stores;
using Sluice.Tests.Infrastructure;

namespace Sluice.Tests.Stores;

/// <summary>
/// One behavioural spec, run against every <see cref="IRateLimitStore"/>. The Redis Lua scripts and the
/// in-memory C# must give identical answers, down to Retry-After and Reset values.
/// </summary>
public abstract class RateLimitStoreContractTests
{
    protected static readonly RateLimitRule Bucket = new(RateLimitAlgorithm.TokenBucket, Limit: 5, Window: TimeSpan.FromSeconds(10));
    protected static readonly RateLimitRule Sliding = new(RateLimitAlgorithm.SlidingWindow, Limit: 3, Window: TimeSpan.FromSeconds(10));

    protected FakeTimeProvider Time { get; } = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

    /// <summary>Creates the store under test. Called after <see cref="Skip"/> checks.</summary>
    protected abstract IRateLimitStore CreateStore();

    /// <summary>Hook for stores with external dependencies (Redis) to skip when unavailable.</summary>
    protected virtual void SkipIfUnavailable() { }

    // Unique per test so a shared Redis never leaks state between tests.
    private readonly string _key = $"test:{Guid.NewGuid():N}";

    private IRateLimitStore Store()
    {
        SkipIfUnavailable();
        return CreateStore();
    }

    // ---------- token bucket ----------

    [SkippableFact]
    public async Task TokenBucket_allows_a_full_burst_then_rejects_with_retry_after()
    {
        var store = Store();
        for (int i = 0; i < 5; i++)
        {
            var d = await store.AcquireAsync(_key, Bucket);
            Assert.True(d.Allowed);
            Assert.Equal(4 - i, d.Remaining);
        }

        var rejected = await store.AcquireAsync(_key, Bucket);

        Assert.False(rejected.Allowed);
        Assert.Equal(0, rejected.Remaining);
        Assert.Equal(TimeSpan.FromSeconds(2), rejected.RetryAfter); // 5 per 10 s = 1 token / 2 s
        Assert.Equal(TimeSpan.FromSeconds(10), rejected.ResetAfter);
    }

    [SkippableFact]
    public async Task TokenBucket_refills_continuously()
    {
        var store = Store();
        for (int i = 0; i < 5; i++) await store.AcquireAsync(_key, Bucket);

        Time.Advance(TimeSpan.FromSeconds(1)); // half a token
        Assert.False((await store.AcquireAsync(_key, Bucket)).Allowed);

        Time.Advance(TimeSpan.FromSeconds(1)); // one full token
        Assert.True((await store.AcquireAsync(_key, Bucket)).Allowed);
        Assert.False((await store.AcquireAsync(_key, Bucket)).Allowed);
    }

    [SkippableFact]
    public async Task TokenBucket_never_exceeds_capacity_after_idle()
    {
        var store = Store();
        await store.AcquireAsync(_key, Bucket);
        Time.Advance(TimeSpan.FromHours(1));

        Assert.Equal(4, (await store.AcquireAsync(_key, Bucket)).Remaining);
    }

    [SkippableFact]
    public async Task TokenBucket_reset_is_time_until_full()
    {
        var store = Store();
        var d = await store.AcquireAsync(_key, Bucket);
        Assert.Equal(TimeSpan.FromSeconds(2), d.ResetAfter);
    }

    // ---------- sliding window ----------

    [SkippableFact]
    public async Task SlidingWindow_rejects_until_oldest_entry_expires()
    {
        var store = Store();
        await store.AcquireAsync(_key, Sliding);                    // t=0
        Time.Advance(TimeSpan.FromSeconds(4));
        await store.AcquireAsync(_key, Sliding);                    // t=4
        var third = await store.AcquireAsync(_key, Sliding);        // t=4
        Assert.True(third.Allowed);
        Assert.Equal(0, third.Remaining);

        var rejected = await store.AcquireAsync(_key, Sliding);

        Assert.False(rejected.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(6), rejected.RetryAfter);  // t=0 entry leaves at t=10
        Assert.Equal(TimeSpan.FromSeconds(10), rejected.ResetAfter); // t=4 entries leave at t=14
    }

    [SkippableFact]
    public async Task SlidingWindow_frees_a_slot_exactly_at_the_window_edge()
    {
        var store = Store();
        for (int i = 0; i < 3; i++) await store.AcquireAsync(_key, Sliding);

        Time.Advance(TimeSpan.FromMilliseconds(9_999));
        Assert.False((await store.AcquireAsync(_key, Sliding)).Allowed);

        Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True((await store.AcquireAsync(_key, Sliding)).Allowed);
    }

    [SkippableFact]
    public async Task SlidingWindow_has_no_fixed_window_boundary_burst()
    {
        var store = Store();
        Time.Advance(TimeSpan.FromMilliseconds(9_900));
        for (int i = 0; i < 3; i++) Assert.True((await store.AcquireAsync(_key, Sliding)).Allowed);

        Time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.False((await store.AcquireAsync(_key, Sliding)).Allowed);
    }

    [SkippableFact]
    public async Task SlidingWindow_rejected_requests_do_not_consume_slots()
    {
        var store = Store();
        for (int i = 0; i < 3; i++) await store.AcquireAsync(_key, Sliding);
        for (int i = 0; i < 20; i++) await store.AcquireAsync(_key, Sliding);

        Time.Advance(TimeSpan.FromSeconds(10));
        var d = await store.AcquireAsync(_key, Sliding);
        Assert.True(d.Allowed);
        Assert.Equal(2, d.Remaining);
    }

    // ---------- shared ----------

    [SkippableFact]
    public async Task Keys_are_independent()
    {
        var store = Store();
        for (int i = 0; i < 5; i++) await store.AcquireAsync(_key, Bucket);

        Assert.False((await store.AcquireAsync(_key, Bucket)).Allowed);
        Assert.True((await store.AcquireAsync(_key + ":other", Bucket)).Allowed);
    }

    [SkippableFact]
    public async Task Algorithms_keep_separate_state_for_the_same_key()
    {
        var store = Store();
        for (int i = 0; i < 3; i++) await store.AcquireAsync(_key, Sliding);

        Assert.True((await store.AcquireAsync(_key, Bucket)).Allowed);
    }

    [SkippableTheory]
    [InlineData(RateLimitAlgorithm.TokenBucket)]
    [InlineData(RateLimitAlgorithm.SlidingWindow)]
    public async Task Concurrent_callers_never_exceed_the_limit(RateLimitAlgorithm algorithm)
    {
        var store = Store();
        var rule = new RateLimitRule(algorithm, 50, TimeSpan.FromMinutes(1));

        var results = await Task.WhenAll(Enumerable.Range(0, 500)
            .Select(_ => Task.Run(async () => await store.AcquireAsync(_key, rule))));

        Assert.Equal(50, results.Count(r => r.Allowed));
    }
}

public sealed class InMemoryStoreContractTests : RateLimitStoreContractTests
{
    protected override IRateLimitStore CreateStore() => new InMemoryRateLimitStore(Time);
}

/// <summary>The same spec against real Redis 7 in a container, exercising the Lua scripts.</summary>
[Collection(RedisCollection.Name)]
public sealed class RedisStoreContractTests : RateLimitStoreContractTests
{
    private readonly RedisFixture _redis;

    public RedisStoreContractTests(RedisFixture redis) => _redis = redis;

    protected override void SkipIfUnavailable() => DockerAvailability.SkipIfUnavailable();

    protected override IRateLimitStore CreateStore() => new RedisRateLimitStore(_redis.Connection, Time, keyPrefix: "contract");

    [SkippableFact]
    public async Task Gateways_with_skewed_clocks_share_limits_safely()
    {
        // Gateway A's clock runs 3 s ahead of gateway B's; both share the same Redis keys.
        SkipIfUnavailable();
        var ahead = new FakeTimeProvider(Time.GetUtcNow() + TimeSpan.FromSeconds(3));
        var gatewayA = new RedisRateLimitStore(_redis.Connection, ahead, "skew");
        var gatewayB = new RedisRateLimitStore(_redis.Connection, Time, "skew");
        string key = $"skew:{Guid.NewGuid():N}";

        for (int i = 0; i < 5; i++) Assert.True((await gatewayA.AcquireAsync(key, Bucket)).Allowed);

        // B sees state stamped "in the future": no refill, no negative tokens, still rejects.
        var d = await gatewayB.AcquireAsync(key, Bucket);
        Assert.False(d.Allowed);
        Assert.InRange(d.RetryAfter, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2));

        // Once B's clock passes A's stamp, refill resumes normally.
        Time.Advance(TimeSpan.FromSeconds(5)); // B is now 2 s past A's last write = one token
        Assert.True((await gatewayB.AcquireAsync(key, Bucket)).Allowed);
    }
}
