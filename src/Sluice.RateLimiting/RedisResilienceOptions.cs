namespace Sluice.RateLimiting;

/// <summary>What to do when the shared (Redis) store cannot answer.</summary>
public enum StoreFailureMode
{
    /// <summary>Use this instance's in-memory limiter. Limits become per instance (see <see cref="RedisResilienceOptions.FallbackLimitFactor"/>).</summary>
    FallbackToLocal,

    /// <summary>Admit every request. Availability over strictness.</summary>
    FailOpen,

    /// <summary>Reject every request with 503. Strictness over availability.</summary>
    FailClosed,
}

/// <summary>Bound from <c>RateLimiting:Resilience</c>.</summary>
public sealed class RedisResilienceOptions
{
    public StoreFailureMode FailureMode { get; set; } = StoreFailureMode.FallbackToLocal;

    /// <summary>Give up on a single Redis call after this long. Keep it far below backend latency.</summary>
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>After a failure, skip Redis for this long before trying it again (avoids paying the timeout on every request).</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Multiplier applied to limits while falling back to local. With N gateway instances behind a
    /// load balancer, <c>1/N</c> keeps the cluster-wide limit roughly the same. Default 1 (no scaling).
    /// </summary>
    public double FallbackLimitFactor { get; set; } = 1.0;
}
