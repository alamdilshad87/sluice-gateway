using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Sluice.Gateway.Resilience;

/// <summary>
/// Sits between YARP and the socket handler. Runs each backend call through the destination's
/// pipeline and turns Polly's exceptions into proper HTTP answers:
/// open circuit → 503 + Retry-After (fail fast), timeout → 504.
/// No retries: proxied requests may be non-idempotent and their bodies are streamed, not buffered.
/// </summary>
public sealed class BackendResilienceHandler : DelegatingHandler
{
    private readonly BackendResiliencePipelines _pipelines;

    public BackendResilienceHandler(BackendResiliencePipelines pipelines) => _pipelines = pipelines;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var pipeline = _pipelines.For(request.RequestUri!);
        try
        {
            return await pipeline.ExecuteAsync(
                static (state, ct) => new ValueTask<HttpResponseMessage>(state.Handler.SendInnerAsync(state.Request, ct)),
                (Handler: this, Request: request),
                cancellationToken).ConfigureAwait(false);
        }
        catch (BrokenCircuitException)
        {
            // Polly 8.4 doesn't expose the remaining break time, so advertise the full break duration (an upper bound).
            return Problem(request, HttpStatusCode.ServiceUnavailable, "Backend circuit is open", _pipelines.Options.BreakDuration);
        }
        catch (TimeoutRejectedException)
        {
            return Problem(request, HttpStatusCode.GatewayTimeout, "Backend timed out", retryAfter: null);
        }
    }

    private Task<HttpResponseMessage> SendInnerAsync(HttpRequestMessage request, CancellationToken ct) =>
        base.SendAsync(request, ct);

    private static HttpResponseMessage Problem(HttpRequestMessage request, HttpStatusCode status, string title, TimeSpan? retryAfter)
    {
        var json = $$"""{"title":"{{title}}","status":{{(int)status}}}""";
        var response = new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new StringContent(json, Encoding.UTF8, "application/problem+json"),
        };
        if (retryAfter is { } wait)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling(wait.TotalSeconds))));
        return response;
    }
}
