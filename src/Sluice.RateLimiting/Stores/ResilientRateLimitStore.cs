using Microsoft.Extensions.Logging;

namespace Sluice.RateLimiting.Stores;

/// <summary>
/// Wraps the shared store (Redis) and applies <see cref="StoreFailureMode"/> when it fails or is slow.
/// After a failure the shared store is skipped for <see cref="RedisResilienceOptions.RetryInterval"/>,
/// then tried again; the first success switches back automatically.
/// </summary>
public sealed class ResilientRateLimitStore : IRateLimitStore
{
    private readonly IRateLimitStore _primary;
    private readonly IRateLimitStore _fallback;
    private readonly RedisResilienceOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ResilientRateLimitStore> _logger;

    // 0 while the primary is healthy; otherwise the unix-ms time at which to try it again.
    private long _retryPrimaryAtMs;

    public ResilientRateLimitStore(
        IRateLimitStore primary,
        IRateLimitStore fallback,
        RedisResilienceOptions options,
        TimeProvider time,
        ILogger<ResilientRateLimitStore> logger)
    {
        _primary = primary;
        _fallback = fallback;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <summary><c>false</c> while requests are being answered by the failure policy instead of the shared store.</summary>
    public bool IsPrimaryAvailable => Volatile.Read(ref _retryPrimaryAtMs) == 0;

    public StoreFailureMode FailureMode => _options.FailureMode;

    /// <summary>Message of the most recent shared-store failure, for health reporting.</summary>
    public string? LastError { get; private set; }

    public async ValueTask<RateLimitDecision> AcquireAsync(string key, RateLimitRule rule, CancellationToken cancellationToken = default)
    {
        long nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        long retryAt = Volatile.Read(ref _retryPrimaryAtMs);

        if (retryAt == 0 || nowMs >= retryAt)
        {
            try
            {
                var decision = await _primary.AcquireAsync(key, rule, cancellationToken)
                    .AsTask()
                    .WaitAsync(_options.OperationTimeout, _time, cancellationToken)
                    .ConfigureAwait(false);

                if (Interlocked.Exchange(ref _retryPrimaryAtMs, 0) != 0)
                    _logger.LogInformation("Shared rate-limit store recovered; leaving {Mode} mode.", _options.FailureMode);
                return decision;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // the caller went away; not a store failure
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                long previous = Interlocked.Exchange(ref _retryPrimaryAtMs, nowMs + (long)_options.RetryInterval.TotalMilliseconds);
                if (previous == 0)
                    _logger.LogWarning(ex, "Shared rate-limit store failed; using {Mode} for {Interval}.", _options.FailureMode, _options.RetryInterval);
            }
        }

        return await DegradedAsync(key, rule, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<RateLimitDecision> DegradedAsync(string key, RateLimitRule rule, CancellationToken cancellationToken)
    {
        switch (_options.FailureMode)
        {
            case StoreFailureMode.FailOpen:
                return new RateLimitDecision(true, rule.Limit, rule.Limit, TimeSpan.Zero, TimeSpan.Zero)
                    { Source = DecisionSource.FailOpen };

            case StoreFailureMode.FailClosed:
                long waitMs = Math.Max(0, Volatile.Read(ref _retryPrimaryAtMs) - _time.GetUtcNow().ToUnixTimeMilliseconds());
                var wait = TimeSpan.FromMilliseconds(Math.Max(waitMs, 1000));
                return new RateLimitDecision(false, rule.Limit, 0, wait, wait)
                    { Source = DecisionSource.FailClosed };

            default:
                var scaled = rule with { Limit = Math.Max(1, (int)Math.Floor(rule.Limit * _options.FallbackLimitFactor)) };
                var local = await _fallback.AcquireAsync(key, scaled, cancellationToken).ConfigureAwait(false);
                return local with { Source = DecisionSource.LocalFallback };
        }
    }
}
