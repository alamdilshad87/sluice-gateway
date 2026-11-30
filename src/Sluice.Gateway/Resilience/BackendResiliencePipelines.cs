using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace Sluice.Gateway.Resilience;

/// <summary>
/// One Polly pipeline per backend destination, keyed by scheme+host+port. Per destination, so one
/// broken instance does not cut off its healthy siblings. From outside in:
/// optional retry (safe requests only) → circuit breaker → timeout.
/// </summary>
public sealed class BackendResiliencePipelines
{
    /// <summary>Set per request by the handler: true only for requests that are safe to send again.</summary>
    public static readonly ResiliencePropertyKey<bool> RetryAllowed = new("sluice.retry-allowed");

    private readonly ConcurrentDictionary<string, ResiliencePipeline<HttpResponseMessage>> _pipelines = new(StringComparer.OrdinalIgnoreCase);
    private readonly BackendResilienceOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<BackendResiliencePipelines> _logger;

    public BackendResiliencePipelines(
        IOptions<BackendResilienceOptions> options, TimeProvider time, ILogger<BackendResiliencePipelines> logger)
    {
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public BackendResilienceOptions Options => _options;

    public ResiliencePipeline<HttpResponseMessage> For(Uri destination) =>
        _pipelines.GetOrAdd(destination.GetLeftPart(UriPartial.Authority), Build);

    private ResiliencePipeline<HttpResponseMessage> Build(string destination)
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage> { Name = $"backend:{destination}", TimeProvider = _time };

        if (_options.RetryAttempts > 0)
        {
            // Outermost: each attempt goes through the breaker, and an open circuit is waited out
            // (BrokenCircuitException is retried) rather than failing immediately.
            builder.AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = _options.RetryAttempts,
                Delay = _options.RetryBaseDelay,
                MaxDelay = _options.RetryMaxDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = args => ValueTask.FromResult(
                    args.Context.Properties.GetValue(RetryAllowed, false) && IsTransient(args.Outcome)),
                OnRetry = args =>
                {
                    args.Outcome.Result?.Dispose(); // free the failed response before trying again
                    _logger.LogInformation("Retrying {Destination} in {Delay} (attempt {Attempt}): {Reason}.",
                        destination, args.RetryDelay, args.AttemptNumber + 1,
                        args.Outcome.Exception?.GetType().Name ?? ((int)args.Outcome.Result!.StatusCode).ToString());
                    return default;
                },
            });
        }

        return builder
            // The breaker sees timeouts from the inner strategy as failures.
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
            {
                FailureRatio = _options.FailureRatio,
                MinimumThroughput = _options.MinimumThroughput,
                SamplingDuration = _options.SamplingDuration,
                BreakDuration = _options.BreakDuration,
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .Handle<HttpRequestException>()
                    .Handle<TimeoutRejectedException>()
                    .HandleResult(r => (int)r.StatusCode >= 500),
                OnOpened = args =>
                {
                    _logger.LogWarning("Circuit OPEN for {Destination} for {Duration}.", destination, args.BreakDuration);
                    return default;
                },
                OnHalfOpened = _ =>
                {
                    _logger.LogInformation("Circuit HALF-OPEN for {Destination}; sending a trial request.", destination);
                    return default;
                },
                OnClosed = _ =>
                {
                    _logger.LogInformation("Circuit CLOSED for {Destination}.", destination);
                    return default;
                },
            })
            .AddTimeout(_options.Timeout)
            .Build();
    }

    /// <summary>
    /// Failures worth retrying: the backend is unreachable or temporarily unavailable (as while a
    /// sleeping instance starts), or our own circuit is open. Timeouts are not retried: the request
    /// already waited the full timeout once.
    /// </summary>
    private static bool IsTransient(Outcome<HttpResponseMessage> outcome) => outcome switch
    {
        { Exception: HttpRequestException or BrokenCircuitException } => true,
        { Result: { } response } => response.StatusCode is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout,
        _ => false,
    };
}
