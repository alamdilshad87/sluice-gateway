using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sluice.Gateway.Telemetry;

/// <summary>
/// The gateway's own OpenTelemetry instruments (exported via Prometheus <c>/metrics</c> and/or OTLP),
/// and the feed for the live dashboard. Tenant is a tag: its cardinality is bounded by configured tenants.
/// </summary>
public sealed class GatewayMetrics
{
    public const string MeterName = "Sluice";

    private static readonly double[] LatencyBucketsSeconds =
        [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];

    private readonly Counter<long> _requests;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _checkDuration;
    private readonly LiveStats _live;

    public GatewayMetrics(IMeterFactory meterFactory, LiveStats live)
    {
        _live = live;
        var meter = meterFactory.Create(MeterName);

        _requests = meter.CreateCounter<long>(
            "sluice.requests",
            unit: "{request}",
            description: "Proxied requests by tenant, route and rate-limit outcome.");

        _duration = meter.CreateHistogram(
            "sluice.request.duration",
            unit: "s",
            description: "End-to-end gateway latency (rate limit check + backend) by tenant.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = LatencyBucketsSeconds });

        _checkDuration = meter.CreateHistogram(
            "sluice.ratelimit.check.duration",
            unit: "s",
            description: "Time spent in the rate-limit store (Redis round trip or local lock).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = LatencyBucketsSeconds });
    }

    public void RecordRequest(GatewayRequestInfo info, string routeId, int statusCode, TimeSpan elapsed)
    {
        string tenant = info.Tenant?.Id ?? "anonymous";
        string plan = info.Tenant?.Plan ?? "none";
        string outcome = OutcomeTag(info.Outcome);

        var tags = new TagList
        {
            { "tenant", tenant },
            { "plan", plan },
            { "route", routeId },
            { "outcome", outcome },
            { "http.response.status_code", statusCode },
        };
        _requests.Add(1, tags);

        _duration.Record(elapsed.TotalSeconds, new TagList
        {
            { "tenant", tenant },
            { "route", routeId },
            { "outcome", outcome },
        });

        if (info.Decision is { } decision)
        {
            _checkDuration.Record(info.CheckDuration.TotalSeconds, new TagList
            {
                { "source", SourceTag(decision.Source) },
            });
        }

        _live.Record(tenant, plan, info.Outcome, elapsed.TotalMilliseconds);
    }

    internal static string OutcomeTag(RequestOutcome outcome) => outcome switch
    {
        RequestOutcome.Allowed => "allowed",
        RequestOutcome.Rejected => "rejected",
        RequestOutcome.FailClosed => "fail_closed",
        RequestOutcome.Unauthorized => "unauthorized",
        _ => "unlimited",
    };

    private static string SourceTag(RateLimiting.DecisionSource source) => source switch
    {
        RateLimiting.DecisionSource.LocalFallback => "local_fallback",
        RateLimiting.DecisionSource.FailOpen => "fail_open",
        RateLimiting.DecisionSource.FailClosed => "fail_closed",
        _ => "store",
    };
}
