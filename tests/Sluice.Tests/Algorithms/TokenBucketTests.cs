using Microsoft.Extensions.Time.Testing;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Algorithms;

namespace Sluice.Tests.Algorithms;

/// <summary>The token-bucket math on its own, with time driven by a <see cref="FakeTimeProvider"/>.</summary>
public class TokenBucketTests
{
    private readonly FakeTimeProvider _time = new();
    private TokenBucket.State _state;
    private bool _isNew = true;

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private RateLimitDecision Acquire(RateLimitRule rule)
    {
        var d = TokenBucket.Acquire(ref _state, _isNew, rule, Now);
        _isNew = false;
        return d;
    }

    [Fact]
    public void New_bucket_starts_full()
    {
        var d = Acquire(new(RateLimitAlgorithm.TokenBucket, 10, TimeSpan.FromMinutes(1)));

        Assert.True(d.Allowed);
        Assert.Equal(9, d.Remaining);
        Assert.Equal(9.0, _state.Tokens);
    }

    [Fact]
    public void Partial_tokens_accumulate_and_remaining_rounds_down()
    {
        var rule = new RateLimitRule(RateLimitAlgorithm.TokenBucket, 10, TimeSpan.FromSeconds(10)); // 1 token/s
        for (int i = 0; i < 10; i++) Acquire(rule);

        _time.Advance(TimeSpan.FromMilliseconds(1_500));
        var d = Acquire(rule); // 1.5 tokens → allowed, 0.5 left

        Assert.True(d.Allowed);
        Assert.Equal(0, d.Remaining);
        Assert.Equal(0.5, _state.Tokens, precision: 9);
        Assert.Equal(TimeSpan.FromMilliseconds(9_500), d.ResetAfter);
    }

    [Fact]
    public void Retry_after_is_time_until_one_whole_token()
    {
        var rule = new RateLimitRule(RateLimitAlgorithm.TokenBucket, 4, TimeSpan.FromSeconds(1)); // 1 token / 250 ms
        for (int i = 0; i < 4; i++) Acquire(rule);
        _time.Advance(TimeSpan.FromMilliseconds(100));

        var d = Acquire(rule);

        Assert.False(d.Allowed);
        Assert.Equal(TimeSpan.FromMilliseconds(150), d.RetryAfter);
    }

    [Fact]
    public void Steady_rate_at_refill_speed_is_always_allowed()
    {
        var rule = new RateLimitRule(RateLimitAlgorithm.TokenBucket, 60, TimeSpan.FromMinutes(1)); // 1/s
        for (int i = 0; i < 60; i++) Acquire(rule); // drain

        for (int i = 0; i < 100; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(Acquire(rule).Allowed);
        }
    }

    [Fact]
    public void Clock_going_backwards_neither_refills_nor_moves_the_refill_mark_back()
    {
        // FakeTimeProvider can't go backwards, so pass an earlier timestamp directly
        // (what another gateway with a slower clock would send).
        var rule = new RateLimitRule(RateLimitAlgorithm.TokenBucket, 2, TimeSpan.FromSeconds(2));
        Acquire(rule);
        long mark = _state.LastRefillMs;

        var d = TokenBucket.Acquire(ref _state, isNew: false, rule, mark - 5_000);

        Assert.True(d.Allowed); // the one token left
        Assert.Equal(mark, _state.LastRefillMs);
        Assert.Equal(0.0, _state.Tokens);
    }

    [Theory]
    [InlineData(1, 1_000)]
    [InlineData(100, 60_000)]
    [InlineData(1_000, 60_000)]
    [InlineData(7, 3_000)]
    public void Over_a_long_run_admissions_match_burst_plus_refill(int limit, int windowMs)
    {
        // Hammer every 10 ms for 3 windows: allowed ≈ capacity + 3 windows of refill.
        var rule = new RateLimitRule(RateLimitAlgorithm.TokenBucket, limit, TimeSpan.FromMilliseconds(windowMs));
        int allowed = 0;
        for (int t = 0; t < windowMs * 3; t += 10)
        {
            if (Acquire(rule).Allowed) allowed++;
            _time.Advance(TimeSpan.FromMilliseconds(10));
        }

        int expected = limit * 4;
        Assert.InRange(allowed, expected - 1, expected);
    }
}
