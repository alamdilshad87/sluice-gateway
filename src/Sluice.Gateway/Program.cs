using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Sluice.Gateway.Dashboard;
using Sluice.Gateway.Health;
using Sluice.Gateway.Proxy;
using Sluice.Gateway.Resilience;
using Sluice.Gateway.Telemetry;
using Sluice.RateLimiting;
using Sluice.RateLimiting.Stores;
using StackExchange.Redis;
using Yarp.ReverseProxy.Forwarder;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();

// ---- Rate limiting: options from "RateLimiting", store chosen by RateLimiting:Store ----
builder.Services.AddOptions<RateLimitingOptions>()
    .Bind(builder.Configuration.GetSection(RateLimitingOptions.SectionName))
    .Validate(o => o.Plans.Count > 0, "RateLimiting:Plans must define at least one plan.")
    .Validate(o => o.Plans.Values.All(p => p.Limit > 0 && p.Window > TimeSpan.Zero),
        "Every plan needs a positive Limit and Window.")
    .Validate(o => o.Resilience.OperationTimeout > TimeSpan.Zero && o.Resilience.RetryInterval > TimeSpan.Zero,
        "RateLimiting:Resilience timeouts must be positive.")
    .Validate(o => o.Resilience.FallbackLimitFactor is > 0 and <= 1,
        "RateLimiting:Resilience:FallbackLimitFactor must be in (0, 1].")
    .ValidateOnStart();

// Only resolved when RateLimiting:Store is Redis.
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var connection = builder.Configuration.GetConnectionString("Redis")
        ?? throw new InvalidOperationException("RateLimiting:Store is Redis but ConnectionStrings:Redis is not set.");
    var config = RedisConnectionString.Parse(connection); // also accepts redis:// and rediss:// URLs
    config.AbortOnConnectFail = false; // keep retrying in the background instead of crashing on startup
    config.ConnectTimeout = 2000;
    config.AsyncTimeout = 1000;        // the store applies its own, shorter timeout on top
    return ConnectionMultiplexer.Connect(config);
});
builder.Services.AddTenantRateLimiting();

// ---- Reverse proxy: routes and clusters from "ReverseProxy" ----
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

// ---- Backend resilience: Polly circuit breaker + timeout per destination ----
builder.Services.AddOptions<BackendResilienceOptions>()
    .Bind(builder.Configuration.GetSection(BackendResilienceOptions.SectionName))
    .Validate(o => o.Timeout > TimeSpan.Zero && o.BreakDuration > TimeSpan.Zero, "BackendResilience durations must be positive.")
    .Validate(o => o.FailureRatio is > 0 and <= 1, "BackendResilience:FailureRatio must be in (0, 1].")
    .Validate(o => o.RetryAttempts is >= 0 and <= 10, "BackendResilience:RetryAttempts must be between 0 and 10.")
    .Validate(o => o.RetryAttempts == 0 || (o.RetryBaseDelay > TimeSpan.Zero && o.RetryMaxDelay >= o.RetryBaseDelay),
        "BackendResilience retry delays must be positive, with RetryMaxDelay >= RetryBaseDelay.")
    .ValidateOnStart();
builder.Services.AddSingleton<BackendResiliencePipelines>();
builder.Services.Replace(ServiceDescriptor.Singleton<IForwarderHttpClientFactory, ResilientForwarderHttpClientFactory>());

// ---- Telemetry: OpenTelemetry metrics (+ traces when OTLP is configured) and the live dashboard ----
var telemetry = builder.Configuration.GetSection(TelemetryOptions.SectionName).Get<TelemetryOptions>() ?? new TelemetryOptions();
builder.Services.Configure<TelemetryOptions>(builder.Configuration.GetSection(TelemetryOptions.SectionName));
builder.Services.AddSingleton<LiveStats>();
builder.Services.AddSingleton<GatewayMetrics>();

// The standard OTEL_EXPORTER_OTLP_ENDPOINT env var turns on OTLP export (e.g. to Grafana, Jaeger, Aspire).
bool otlp = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
var otel = builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(
        serviceName: builder.Configuration["OTEL_SERVICE_NAME"] ?? "sluice",
        serviceInstanceId: telemetry.ResolvedInstanceName))
    .WithMetrics(m =>
    {
        m.AddMeter(GatewayMetrics.MeterName)
         .AddAspNetCoreInstrumentation()
         .AddHttpClientInstrumentation();
        if (telemetry.PrometheusEnabled) m.AddPrometheusExporter();
    });
if (otlp)
{
    otel.WithTracing(t => t
            .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/hubs"))
            .AddHttpClientInstrumentation()
            .AddSource("Yarp.ReverseProxy"))
        .UseOtlpExporter();
}

if (telemetry.DashboardEnabled)
{
    builder.Services.AddSignalR();
    builder.Services.AddSingleton<DashboardConnections>();
    builder.Services.AddSingleton<StatsSnapshotProvider>();
    builder.Services.AddHostedService<StatsBroadcaster>();
}

// ---- Health ----
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddCheck<RateLimitStoreHealthCheck>("rate-limit-store", tags: ["ready"])
    .AddCheck<BackendsHealthCheck>("backends", tags: ["ready"]);

var app = builder.Build();

// Connect to Redis at startup rather than on the first request.
if (app.Services.GetRequiredService<IOptions<RateLimitingOptions>>().Value.Store == StoreKind.Redis)
    app.Services.GetRequiredService<IConnectionMultiplexer>();

app.MapGet("/", () => Results.Text(
    "Sluice rate-limiting gateway. Proxied routes require an X-Api-Key header.\n" +
    "Dashboard: /dashboard   Metrics: /metrics   Health: /health, /health/live", "text/plain"));

if (telemetry.DashboardEnabled)
{
    app.UseStaticFiles();
    app.MapGet("/dashboard", () => Results.Redirect("/dashboard/index.html"));
    app.MapHub<StatsHub>("/hubs/stats");
}

if (telemetry.PrometheusEnabled)
    app.MapPrometheusScrapingEndpoint(); // GET /metrics

// /health: everything, as JSON (Healthy/Degraded = 200, Unhealthy = 503).
app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = HealthResponseWriter.WriteAsync });
// /health/live: process is up (for container restarts); never depends on Redis or backends.
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = c => c.Tags.Contains("live"),
    ResponseWriter = HealthResponseWriter.WriteAsync,
});

app.MapReverseProxy(proxy =>
{
    // Outermost: times and records every proxied request, including 401/429 answers.
    proxy.UseMiddleware<TelemetryMiddleware>();
    // Reject over-limit traffic before spending anything on load balancing or the backend.
    proxy.UseMiddleware<RateLimitMiddleware>();
    // A custom pipeline replaces YARP's defaults, so add them back explicitly.
    proxy.UseSessionAffinity();
    proxy.UseLoadBalancing();
    proxy.UsePassiveHealthChecks();
});

app.Run();

/// <summary>Exposed for WebApplicationFactory in integration tests.</summary>
public partial class Program;
