using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Forwarder;

namespace Sluice.Gateway.Resilience;

/// <summary>Plugs <see cref="BackendResilienceHandler"/> into the HTTP client YARP builds for each cluster.</summary>
public sealed class ResilientForwarderHttpClientFactory : ForwarderHttpClientFactory
{
    private readonly BackendResiliencePipelines _pipelines;
    private readonly bool _enabled;

    public ResilientForwarderHttpClientFactory(
        ILogger<ForwarderHttpClientFactory> logger,
        BackendResiliencePipelines pipelines,
        IOptions<BackendResilienceOptions> options)
        : base(logger)
    {
        _pipelines = pipelines;
        _enabled = options.Value.Enabled;
    }

    protected override HttpMessageHandler WrapHandler(ForwarderHttpClientContext context, HttpMessageHandler handler)
    {
        var inner = base.WrapHandler(context, handler);
        return _enabled ? new BackendResilienceHandler(_pipelines) { InnerHandler = inner } : inner;
    }
}
