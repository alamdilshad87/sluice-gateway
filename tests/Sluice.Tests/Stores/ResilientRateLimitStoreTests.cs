using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Stores;

namespace Sluice.Tests.Stores;

public class ResilientRateLimitStoreTests
{
    private static readonly RateLimitRule Rule = new(RateLimitAlgorithm.TokenBucket, 4, TimeSpan.FromMinutes(1));

    private readonly FakeTimeProvider _time = new();
    private readonly ControllableStore _redis = new();

    private ResilientRateLimitStore Create(StoreFailureMode mode, double factor = 1.0) => new(
        _redis,
        new InMemoryRateLimitStore(_time),
        new RedisResilienceOptions
        {
            FailureMode = mode,
            OperationTimeout = TimeSpan.FromMilliseconds(250),
            RetryInterval = TimeSpan.FromSeconds(5),
            FallbackLimitFactor = factor,
        },
        _time,
        NullLogger<ResilientRateLimitStore>.Instance);

    [Fact]
    public async Task Uses_primary_while_it_is_healthy()
    {
        var store = Create(StoreFailureMode.FallbackToLocal);

        var d = await store.AcquireAsync("k", Rule);

        Assert.Equal(DecisionSource.Store, d.Source);
        Assert.True(store.IsPrimaryAvailable);
    }

    [Fact]
    public async Task Falls_back_to_local_limiter_when_primary_throws()
    {
        var store = Create(StoreFailureMode.FallbackToLocal);
        _redis.Mode = ControllableStore.Behaviour.Throw;

        var results = new List<RateLimitDecision>();
        for (int i = 0; i < 5; i++) results.Add(await store.AcquireAsync("k", Rule));

        Assert.All(results, r => Assert.Equal(DecisionSource.LocalFallback, r.Source));
        Assert.Equal(4, results.Count(r => r.Allowed)); // local limiter still enforces the limit
        Assert.False(store.IsPrimaryAvailable);
    }

    [Fact]
    public async Task Fallback_limit_can_be_scaled_down_per_instance()
    {
        var store = Create(StoreFailureMode.FallbackToLocal, factor: 0.5);
        _redis.Mode = ControllableStore.Behaviour.Throw;

        int allowed = 0;
        for (int i = 0; i < 4; i++) if ((await store.AcquireAsync("k", Rule)).Allowed) allowed++;

        Assert.Equal(2, allowed);
    }

    [Fact]
    public async Task Fail_open_admits_everything()
    {
        var store = Create(StoreFailureMode.FailOpen);
        _redis.Mode = ControllableStore.Behaviour.Throw;

        for (int i = 0; i < 20; i++)
        {
            var d = await store.AcquireAsync("k", Rule);
            Assert.True(d.Allowed);
            Assert.Equal(DecisionSource.FailOpen, d.Source);
        }
    }

    [Fact]
    public async Task Fail_closed_rejects_everything_until_retry()
    {
        var store = Create(StoreFailureMode.FailClosed);
        _redis.Mode = ControllableStore.Behaviour.Throw;

        var d = await store.AcquireAsync("k", Rule);

        Assert.False(d.Allowed);
        Assert.Equal(DecisionSource.FailClosed, d.Source);
        Assert.Equal(TimeSpan.FromSeconds(5), d.RetryAfter);
    }

    [Fact]
    public async Task Skips_primary_during_retry_interval_then_recovers()
    {
        var store = Create(StoreFailureMode.FallbackToLocal);
        _redis.Mode = ControllableStore.Behaviour.Throw;
        await store.AcquireAsync("k", Rule);
        Assert.Equal(1, _redis.Calls);

        // Within the interval Redis is not even tried.
        _redis.Mode = ControllableStore.Behaviour.Succeed;
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(DecisionSource.LocalFallback, (await store.AcquireAsync("k", Rule)).Source);
        Assert.Equal(1, _redis.Calls);

        // After it, Redis is retried and, on success, used again.
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(DecisionSource.Store, (await store.AcquireAsync("k", Rule)).Source);
        Assert.Equal(2, _redis.Calls);
        Assert.True(store.IsPrimaryAvailable);
    }

    [Fact]
    public async Task Slow_primary_counts_as_failure_after_operation_timeout()
    {
        var store = Create(StoreFailureMode.FallbackToLocal);
        _redis.Mode = ControllableStore.Behaviour.Hang;

        var pending = store.AcquireAsync("k", Rule).AsTask();
        Assert.False(pending.IsCompleted);

        _time.Advance(TimeSpan.FromMilliseconds(250));
        var d = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DecisionSource.LocalFallback, d.Source);
        Assert.False(store.IsPrimaryAvailable);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_treated_as_a_store_failure()
    {
        var store = Create(StoreFailureMode.FallbackToLocal);
        _redis.Mode = ControllableStore.Behaviour.Hang;
        using var cts = new CancellationTokenSource();

        var pending = store.AcquireAsync("k", Rule, cts.Token).AsTask();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(store.IsPrimaryAvailable);
    }
}
