using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Sluice.Gateway.Resilience;

namespace Sluice.Tests.Resilience;

public class BackendResilienceHandlerTests
{
    private static readonly BackendResilienceOptions Options = new()
    {
        Timeout = TimeSpan.FromMilliseconds(200),
        FailureRatio = 0.5,
        MinimumThroughput = 2,
        SamplingDuration = TimeSpan.FromSeconds(30),
        BreakDuration = TimeSpan.FromSeconds(5),
    };

    private static HttpMessageInvoker Invoker(StubBackend backend, TimeProvider time)
    {
        var pipelines = new BackendResiliencePipelines(
            Microsoft.Extensions.Options.Options.Create(Options), time, NullLogger<BackendResiliencePipelines>.Instance);
        return new HttpMessageInvoker(new BackendResilienceHandler(pipelines) { InnerHandler = backend });
    }

    private static Task<HttpResponseMessage> Get(HttpMessageInvoker invoker, string url = "http://backend-a/x") =>
        invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), CancellationToken.None);

    [Fact]
    public async Task Healthy_backend_passes_through()
    {
        var backend = new StubBackend(HttpStatusCode.OK);
        var response = await Get(Invoker(backend, new FakeTimeProvider()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task Circuit_opens_after_failures_and_fails_fast_with_503()
    {
        var time = new FakeTimeProvider();
        var backend = new StubBackend(HttpStatusCode.InternalServerError);
        var invoker = Invoker(backend, time);

        Assert.Equal(HttpStatusCode.InternalServerError, (await Get(invoker)).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await Get(invoker)).StatusCode);

        var fastFail = await Get(invoker);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, fastFail.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), fastFail.Headers.RetryAfter?.Delta);
        Assert.Equal(2, backend.Calls); // the backend was not called while open
    }

    [Fact]
    public async Task Circuit_closes_again_after_a_successful_trial_call()
    {
        var time = new FakeTimeProvider();
        var backend = new StubBackend(HttpStatusCode.InternalServerError);
        var invoker = Invoker(backend, time);
        await Get(invoker);
        await Get(invoker);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Get(invoker)).StatusCode);

        backend.Status = HttpStatusCode.OK;
        time.Advance(Options.BreakDuration);

        Assert.Equal(HttpStatusCode.OK, (await Get(invoker)).StatusCode); // half-open trial
        Assert.Equal(HttpStatusCode.OK, (await Get(invoker)).StatusCode); // closed
    }

    [Fact]
    public async Task Circuits_are_per_destination()
    {
        var backend = new StubBackend(HttpStatusCode.InternalServerError);
        var invoker = Invoker(backend, new FakeTimeProvider());
        await Get(invoker, "http://backend-a/x");
        await Get(invoker, "http://backend-a/y");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Get(invoker, "http://backend-a/z")).StatusCode);

        backend.Status = HttpStatusCode.OK;
        Assert.Equal(HttpStatusCode.OK, (await Get(invoker, "http://backend-b/x")).StatusCode);
    }

    [Fact]
    public async Task Slow_backend_returns_504()
    {
        var backend = new StubBackend(HttpStatusCode.OK) { Delay = TimeSpan.FromSeconds(30) };
        var response = await Get(Invoker(backend, TimeProvider.System));

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
    }

    [Fact]
    public async Task Connection_errors_count_towards_opening_the_circuit()
    {
        var backend = new StubBackend(HttpStatusCode.OK) { Throw = true };
        var invoker = Invoker(backend, new FakeTimeProvider());

        await Assert.ThrowsAsync<HttpRequestException>(() => Get(invoker));
        await Assert.ThrowsAsync<HttpRequestException>(() => Get(invoker));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Get(invoker)).StatusCode);
    }

    private sealed class StubBackend(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = status;
        public TimeSpan Delay { get; init; }
        public bool Throw { get; init; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (Throw) throw new HttpRequestException("connection refused");
            return new HttpResponseMessage(Status) { RequestMessage = request };
        }
    }
}
