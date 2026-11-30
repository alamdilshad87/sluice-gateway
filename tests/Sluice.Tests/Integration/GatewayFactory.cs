using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Sluice.Tests.Integration;

/// <summary>
/// Hosts the real gateway in-memory, pointed at a throwaway Kestrel backend on a random port,
/// with a fake clock so tests can move time forward deterministically.
/// </summary>
public sealed class GatewayFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private WebApplication? _backend;
    private string _backendUrl = "";
    private int _backendFailCalls;

    /// <summary>How many times the backend's <c>/api/fail</c> endpoint was actually reached.</summary>
    public int BackendFailCalls => Volatile.Read(ref _backendFailCalls);

    public FakeTimeProvider Time { get; } = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

    /// <summary>Extra configuration (e.g. Redis settings). Set before the first client is created.</summary>
    public Dictionary<string, string?> Settings { get; } = new();

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _backend = builder.Build();
        _backend.MapGet("/api/fail", (HttpContext ctx) =>
        {
            Interlocked.Increment(ref _backendFailCalls);
            return Results.StatusCode(500);
        });
        _backend.MapGet("/{**path}", (HttpContext ctx) => Results.Ok(new { path = ctx.Request.Path.Value }));
        await _backend.StartAsync();
        _backendUrl = _backend.Urls.First();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        var settings = new Dictionary<string, string?>
        {
            ["RateLimiting:Store"] = "InMemory",
            ["ReverseProxy:Clusters:demo:Destinations:demo-1:Address"] = _backendUrl,
        };
        foreach (var (key, value) in Settings) settings[key] = value;
        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);
        });
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        if (_backend is not null) await _backend.DisposeAsync();
    }
}
