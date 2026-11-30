namespace Sluice.Gateway.Resilience;

/// <summary>Bound from <c>BackendResilience</c>. Applies to every proxied backend destination.</summary>
public sealed class BackendResilienceOptions
{
    public const string SectionName = "BackendResilience";

    public bool Enabled { get; set; } = true;

    /// <summary>Max time to wait for a backend's response headers before returning 504.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Open the circuit when at least this share of sampled calls failed (5xx, timeout, connection error).</summary>
    public double FailureRatio { get; set; } = 0.5;

    /// <summary>Minimum calls in the sampling window before the circuit may open.</summary>
    public int MinimumThroughput { get; set; } = 10;

    public TimeSpan SamplingDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the circuit stays open (requests fail fast with 503) before a trial call.</summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Retries for safe requests (GET/HEAD/OPTIONS without a body) when a backend answers 502/503/504,
    /// is unreachable, or its circuit is open. 0 (default) disables retries. Useful where backends
    /// sleep and wake on demand, such as free hosting tiers.
    /// </summary>
    public int RetryAttempts { get; set; }

    /// <summary>First retry delay; doubles each attempt (with jitter) up to <see cref="RetryMaxDelay"/>.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(8);
}
