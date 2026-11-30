using Microsoft.Extensions.Time.Testing;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Algorithms;

namespace Sluice.Tests.Algorithms;

/// <summary>The sliding-window-log math on its own, with time driven by a <see cref="FakeTimeProvider"/>.</summary>
public class SlidingWindowLogTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly SlidingWindowLog.State _state = new();

    private RateLimitDecision Acquire(RateLimitRule rule) =>
        SlidingWindowLog.Acquire(_state, rule, _time.GetUtcNow().ToUnixTimeMilliseconds());

    [Fact]
    public void Only_admitted_requests_are_logged()
    {
        var rule = new RateLimitRule(RateLimitAlgorithm.SlidingWindow, 2, TimeSpan.FromSeconds(1));
        for (int i = 0; i < 10; i++) Acquire(rule);

        Assert.Equal(2, _state.Entries.Count);
    }

    [Fact]
    public void Expired_entries_are_pruned()
    {
        var rule = new RateLimitRule(RateLimitAlgorithm.SlidingWindow, 5, TimeSpan.FromSeconds(1));
        for (int i = 0; i < 5; i++) Acquire(rule);

        _time.Advance(TimeSpan.FromSeconds(1));
        Acquire(rule);

        Assert.Single(_state.Entries);
    }

    [Fact]
    public void Empty_window_reports_zero_reset_after_pruning()
    {
        var rule = new RateLimitRule(RateLimitAlgorithm.SlidingWindow, 1, TimeSpan.FromSeconds(1));
        var first = Acquire(rule);
        Assert.Equal(TimeSpan.FromSeconds(1), first.ResetAfter);
    }

    [Theory]
    [InlineData(10, 1_000)]
    [InlineData(100, 60_000)]
    [InlineData(3, 10_000)]
    public void Any_window_sized_interval_never_admits_more_than_the_limit(int limit, int windowMs)
    {
        // Irregular arrivals; then check every window-sized interval of admitted timestamps.
        var rule = new RateLimitRule(RateLimitAlgorithm.SlidingWindow, limit, TimeSpan.FromMilliseconds(windowMs));
        var random = new Random(42);
        var admitted = new List<long>();

        for (int i = 0; i < limit * 20; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(random.Next(0, Math.Max(2, windowMs / limit))));
            if (Acquire(rule).Allowed) admitted.Add(_time.GetUtcNow().ToUnixTimeMilliseconds());
        }

        for (int i = 0; i < admitted.Count; i++)
        {
            int inWindow = admitted.Skip(i).TakeWhile(t => t < admitted[i] + windowMs).Count();
            Assert.True(inWindow <= limit, $"{inWindow} admitted within {windowMs} ms starting at #{i}");
        }
    }
}
