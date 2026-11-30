using Microsoft.Extensions.Time.Testing;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Stores;

namespace Sluice.Tests.Stores;

/// <summary>Behaviour specific to the in-memory store (the shared spec is in <see cref="RateLimitStoreContractTests"/>).</summary>
public class InMemoryRateLimitStoreTests
{
    private static readonly RateLimitRule Rule = new(RateLimitAlgorithm.TokenBucket, 5, TimeSpan.FromSeconds(10));
    private readonly FakeTimeProvider _time = new();
    private readonly InMemoryRateLimitStore _store;

    public InMemoryRateLimitStoreTests() => _store = new InMemoryRateLimitStore(_time);

    [Fact]
    public async Task Sweep_drops_keys_whose_state_has_fully_reset()
    {
        await _store.AcquireAsync("k", Rule);
        Assert.Equal(1, _store.Count);

        _time.Advance(TimeSpan.FromSeconds(1));
        _store.Sweep(_time.GetUtcNow().ToUnixTimeMilliseconds());
        Assert.Equal(1, _store.Count); // not refilled yet

        _time.Advance(TimeSpan.FromSeconds(1));
        _store.Sweep(_time.GetUtcNow().ToUnixTimeMilliseconds());
        Assert.Equal(0, _store.Count);
    }

    [Fact]
    public async Task Swept_key_behaves_like_a_new_key()
    {
        for (int i = 0; i < 5; i++) await _store.AcquireAsync("k", Rule);
        _time.Advance(TimeSpan.FromSeconds(10));
        _store.Sweep(_time.GetUtcNow().ToUnixTimeMilliseconds());

        Assert.Equal(4, (await _store.AcquireAsync("k", Rule)).Remaining);
    }

    [Fact]
    public async Task Invalid_rules_are_rejected()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _store.AcquireAsync("k", Rule with { Limit = 0 }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _store.AcquireAsync("k", Rule with { Window = TimeSpan.Zero }).AsTask());
    }
}
