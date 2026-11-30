using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Sluice.Gateway.Resilience;

/// <summary>
/// One Polly pipeline (circuit breaker around a timeout) per backend destination, keyed by
/// scheme+host+port. Per destination, so one broken instance does not cut off its healthy siblings.
/// </summary>
public sealed class BackendResiliencePipelines
{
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

    private ResiliencePipeline<HttpResponseMessage> Build(string destination) =>
        new ResiliencePipelineBuilder<HttpResponseMessage> { Name = $"backend:{destination}", TimeProvider = _time }
            // Outer: the breaker sees timeouts from the inner strategy as failures.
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
