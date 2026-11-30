using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Sluice.Gateway.Resilience;

/// <summary>
/// Sits between YARP and the socket handler. Runs each backend call through the destination's
/// pipeline and turns Polly's exceptions into proper HTTP answers:
/// open circuit → 503 + Retry-After (fail fast), timeout → 504.
/// Retries are off by default. When enabled they apply only to safe requests (GET/HEAD/OPTIONS
/// without a body): other requests may not be idempotent, and their bodies are streamed, not buffered.
/// </summary>
public sealed class BackendResilienceHandler : DelegatingHandler
{
    private readonly BackendResiliencePipelines _pipelines;

    public BackendResilienceHandler(BackendResiliencePipelines pipelines) => _pipelines = pipelines;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var pipeline = _pipelines.For(request.RequestUri!);
        var context = ResilienceContextPool.Shared.Get(cancellationToken);
        context.Properties.Set(BackendResiliencePipelines.RetryAllowed, IsSafeToRetry(request));
        try
        {
            return await pipeline.ExecuteAsync(
                static (ctx, state) => new ValueTask<HttpResponseMessage>(state.Handler.SendInnerAsync(state.Request, ctx.CancellationToken)),
                context,
                (Handler: this, Request: request)).ConfigureAwait(false);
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
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    /// <summary>Safe (RFC 9110) methods without a body: sending them twice has no extra effect.</summary>
    internal static bool IsSafeToRetry(HttpRequestMessage request) =>
        request.Content is null
        && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head || request.Method == HttpMethod.Options);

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
