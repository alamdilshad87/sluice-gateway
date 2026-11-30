using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Gateway.Resilience;

namespace Sluice.Tests.Resilience;

/// <summary>Optional retries for safe requests (used where backends sleep and wake, e.g. free hosting).</summary>
public class BackendRetryTests
{
    private static BackendResilienceOptions Options(int retries = 3, int minimumThroughput = 100, double breakSeconds = 15) => new()
    {
        Timeout = TimeSpan.FromSeconds(5),
        FailureRatio = 0.5,
        MinimumThroughput = minimumThroughput,
        SamplingDuration = TimeSpan.FromSeconds(30),
        BreakDuration = TimeSpan.FromSeconds(breakSeconds),
        RetryAttempts = retries,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10),
        RetryMaxDelay = TimeSpan.FromMilliseconds(50),
    };

    private static HttpMessageInvoker Invoker(HttpMessageHandler inner, BackendResilienceOptions options)
    {
        var pipelines = new BackendResiliencePipelines(
            Microsoft.Extensions.Options.Options.Create(options), TimeProvider.System, NullLogger<BackendResiliencePipelines>.Instance);
        return new HttpMessageInvoker(new BackendResilienceHandler(pipelines) { InnerHandler = inner });
    }

    private static Task<HttpResponseMessage> Send(HttpMessageInvoker invoker, HttpMethod method, string url = "http://backend/x", HttpContent? content = null) =>
        invoker.SendAsync(new HttpRequestMessage(method, url) { Content = content }, CancellationToken.None);

    [Fact]
    public async Task Get_is_retried_while_the_backend_wakes_up()
    {
        var backend = new ScriptedBackend(HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        var response = await Send(Invoker(backend, Options()), HttpMethod.Get);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, backend.Calls);
    }

    [Fact]
    public async Task Post_is_never_retried()
    {
        var backend = new ScriptedBackend(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        var response = await Send(Invoker(backend, Options()), HttpMethod.Post, content: new StringContent("order"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task Get_with_a_body_is_not_retried()
    {
        var backend = new ScriptedBackend(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        var response = await Send(Invoker(backend, Options()), HttpMethod.Get, content: new StringContent("unusual"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task Application_errors_are_not_retried()
    {
        var backend = new ScriptedBackend(HttpStatusCode.InternalServerError, HttpStatusCode.OK);

        var response = await Send(Invoker(backend, Options()), HttpMethod.Get);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task Gives_up_after_the_configured_attempts()
    {
        var backend = new ScriptedBackend(HttpStatusCode.ServiceUnavailable); // always

        var response = await Send(Invoker(backend, Options(retries: 2)), HttpMethod.Get);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(3, backend.Calls); // 1 try + 2 retries
    }

    [Fact]
    public async Task Disabled_by_default()
    {
        var backend = new ScriptedBackend(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        var response = await Send(Invoker(backend, Options(retries: 0)), HttpMethod.Get);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task Connection_errors_are_retried()
    {
        var backend = new ScriptedBackend(HttpStatusCode.OK) { FailFirstWithConnectionError = 2 };

        var response = await Send(Invoker(backend, Options()), HttpMethod.Get);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, backend.Calls);
    }

    [Fact]
    public async Task An_open_circuit_is_waited_out_instead_of_failing_the_request()
    {
        // Two failures open the circuit (minimum throughput 2) for 0.5 s; the retry keeps waiting
        // through BrokenCircuitException until the half-open trial reaches the now-healthy backend.
        var backend = new ScriptedBackend(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        var options = Options(retries: 10, minimumThroughput: 2, breakSeconds: 0.5);
        options.RetryBaseDelay = TimeSpan.FromMilliseconds(50);
        options.RetryMaxDelay = TimeSpan.FromMilliseconds(200);

        var response = await Send(Invoker(backend, options), HttpMethod.Get);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, backend.Calls); // the backend was not called while the circuit was open
    }

    [Fact]
    public async Task Retries_resend_the_same_request_over_a_real_socket()
    {
        // YARP passes one HttpRequestMessage down the handler chain; prove it can be sent again
        // through the real SocketsHttpHandler, against a real Kestrel server.
        int hits = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/wake", () => Interlocked.Increment(ref hits) <= 2 ? Results.StatusCode(503) : Results.Ok("awake"));
        await server.StartAsync();

        using var invoker = Invoker(new SocketsHttpHandler(), Options());
        var response = await Send(invoker, HttpMethod.Get, $"{server.Urls.First()}/wake");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"awake\"", await response.Content.ReadAsStringAsync());
        Assert.Equal(3, hits);
    }

    [Theory]
    [InlineData("GET", true)]
    [InlineData("HEAD", true)]
    [InlineData("OPTIONS", true)]
    [InlineData("POST", false)]
    [InlineData("PUT", false)]
    [InlineData("DELETE", false)]
    [InlineData("PATCH", false)]
    public void Only_safe_methods_are_retryable(string method, bool expected) =>
        Assert.Equal(expected, BackendResilienceHandler.IsSafeToRetry(new HttpRequestMessage(new HttpMethod(method), "http://x/")));

    /// <summary>Answers with the given statuses in order, repeating the last one.</summary>
    private sealed class ScriptedBackend(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int FailFirstWithConnectionError { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int call = Calls++;
            if (call < FailFirstWithConnectionError) throw new HttpRequestException("connection refused");
            var status = statuses[Math.Min(call - FailFirstWithConnectionError, statuses.Length - 1)];
            return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request });
        }
    }
}
