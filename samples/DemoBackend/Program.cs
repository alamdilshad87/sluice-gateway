// A tiny upstream service for the gateway to proxy to. Every response says which
// instance served it, which makes load balancing and failover visible in demos.
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

var instance = builder.Configuration["InstanceName"] ?? Environment.MachineName;

app.MapGet("/api/hello", () => Results.Ok(new { message = "Hello from the demo backend", instance, at = DateTimeOffset.UtcNow }));

app.MapGet("/api/items/{id:int}", (int id) => Results.Ok(new { id, name = $"Item {id}", instance }));

app.MapGet("/reports/daily", () => Results.Ok(new
{
    report = "daily",
    instance,
    generatedAt = DateTimeOffset.UtcNow,
    totals = new { orders = Random.Shared.Next(100, 500), revenue = Math.Round(Random.Shared.NextDouble() * 10_000, 2) },
}));

app.MapGet("/public/status", () => Results.Ok(new { status = "ok", instance }));

// Probed by the gateway's active health checks.
app.MapGet("/health", () => Results.Ok(new { status = "Healthy", instance }));

// Failure injection for demoing the gateway's timeout and circuit breaker.
// /api/slow?ms=15000       → exceeds the gateway's 10 s backend timeout → 504
// /api/flaky?failRate=0.8  → 80% of calls return 500 → circuit opens → 503 fast-fail
app.MapGet("/api/slow", async (int? ms, CancellationToken ct) =>
{
    await Task.Delay(Math.Clamp(ms ?? 2000, 0, 60_000), ct);
    return Results.Ok(new { delayedMs = ms ?? 2000, instance });
});

app.MapGet("/api/flaky", (double? failRate) =>
    Random.Shared.NextDouble() < Math.Clamp(failRate ?? 0.5, 0, 1)
        ? Results.Problem(statusCode: 500, title: "Injected failure", detail: $"instance {instance}")
        : Results.Ok(new { ok = true, instance }));

app.Run();
