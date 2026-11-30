namespace Sluice.Gateway.Telemetry;

/// <summary>
/// Rolling, in-process view of the last 60 seconds of traffic for the live dashboard.
/// One bucket per second in a ring buffer; recording takes one short lock on the current bucket.
/// This is per gateway instance (the dashboard says which instance it is showing).
/// </summary>
public sealed class LiveStats
{
    public const int WindowSeconds = 60;
    private const int LatencyWindowSeconds = 10;
    private const int TopTenantCount = 5;

    // Upper bounds (ms) of the latency histogram buckets; the last bucket is open-ended.
    internal static readonly double[] LatencyBoundsMs = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000];

    private readonly TimeProvider _time;
    private readonly Bucket[] _buckets = new Bucket[WindowSeconds];
    private readonly DateTimeOffset _startedAt;
    private long _totalRequests, _totalAllowed, _totalRejected;

    public LiveStats(TimeProvider time)
    {
        _time = time;
        _startedAt = time.GetUtcNow();
        for (int i = 0; i < _buckets.Length; i++) _buckets[i] = new Bucket();
    }

    public void Record(string tenant, string plan, RequestOutcome outcome, double latencyMs)
    {
        long second = _time.GetUtcNow().ToUnixTimeSeconds();
        var bucket = _buckets[second % WindowSeconds];
        bool rejected = outcome is RequestOutcome.Rejected or RequestOutcome.FailClosed;

        lock (bucket)
        {
            bucket.EnsureSecond(second);
            bucket.Total++;
            if (rejected) bucket.Rejected++;
            else if (outcome is RequestOutcome.Allowed or RequestOutcome.Unlimited) bucket.Allowed++;
            else bucket.Unauthorized++;

            bucket.Latency[LatencyBucketIndex(latencyMs)]++;

            if (!bucket.Tenants.TryGetValue(tenant, out var t))
                bucket.Tenants[tenant] = t = new TenantCount(plan);
            t.Requests++;
            if (rejected) t.Rejected++;
        }

        Interlocked.Increment(ref _totalRequests);
        if (rejected) Interlocked.Increment(ref _totalRejected);
        else if (outcome is RequestOutcome.Allowed or RequestOutcome.Unlimited) Interlocked.Increment(ref _totalAllowed);
    }

    public LiveStatsSnapshot Snapshot(string instance, string store)
    {
        var now = _time.GetUtcNow();
        long current = now.ToUnixTimeSeconds();

        // The series and "requests per second" use completed seconds only, so numbers don't dip mid-second.
        var series = new List<SeriesPoint>(WindowSeconds - 1);
        var tenants = new Dictionary<string, (string Plan, long Requests, long Rejected)>();
        var latency = new long[LatencyBoundsMs.Length + 1];

        for (long s = current - (WindowSeconds - 1); s <= current; s++)
        {
            var bucket = _buckets[((s % WindowSeconds) + WindowSeconds) % WindowSeconds];
            lock (bucket)
            {
                bool live = bucket.Second == s;
                if (s < current)
                {
                    series.Add(live
                        ? new SeriesPoint(s, bucket.Allowed, bucket.Rejected, bucket.Unauthorized)
                        : new SeriesPoint(s, 0, 0, 0));
                }
                if (!live) continue;

                foreach (var (id, count) in bucket.Tenants)
                {
                    tenants.TryGetValue(id, out var acc);
                    tenants[id] = (count.Plan, acc.Requests + count.Requests, acc.Rejected + count.Rejected);
                }
                if (s > current - LatencyWindowSeconds)
                    for (int i = 0; i < latency.Length; i++) latency[i] += bucket.Latency[i];
            }
        }

        var last = series.Count > 0 ? series[^1] : new SeriesPoint(current - 1, 0, 0, 0);
        var last10 = series.TakeLast(10).ToArray();
        double avgRps10 = last10.Length == 0 ? 0 : last10.Sum(p => p.Allowed + p.Rejected + p.Unauthorized) / (double)last10.Length;

        var top = tenants
            .OrderByDescending(t => t.Value.Requests)
            .ThenBy(t => t.Key, StringComparer.Ordinal)
            .Take(TopTenantCount)
            .Select(t => new TenantStat(t.Key, t.Value.Plan, t.Value.Requests, t.Value.Rejected,
                Math.Round(t.Value.Requests / (double)WindowSeconds, 2)))
            .ToArray();

        return new LiveStatsSnapshot(
            Instance: instance,
            Store: store,
            Timestamp: now,
            UptimeSeconds: (long)(now - _startedAt).TotalSeconds,
            RequestsPerSecond: last.Allowed + last.Rejected + last.Unauthorized,
            AllowedPerSecond: last.Allowed,
            RejectedPerSecond: last.Rejected,
            AverageRps10s: Math.Round(avgRps10, 2),
            TotalRequests: Interlocked.Read(ref _totalRequests),
            TotalAllowed: Interlocked.Read(ref _totalAllowed),
            TotalRejected: Interlocked.Read(ref _totalRejected),
            LatencyMs: new LatencyStat(Percentile(latency, 0.50), Percentile(latency, 0.95), Percentile(latency, 0.99)),
            TopTenants: top,
            Series: series);
    }

    private static int LatencyBucketIndex(double ms)
    {
        for (int i = 0; i < LatencyBoundsMs.Length; i++)
            if (ms <= LatencyBoundsMs[i]) return i;
        return LatencyBoundsMs.Length;
    }

    /// <summary>Estimates a percentile from the histogram by interpolating linearly inside the bucket.</summary>
    internal static double Percentile(long[] counts, double p)
    {
        long total = counts.Sum();
        if (total == 0) return 0;

        double rank = p * total;
        long seen = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            if (counts[i] == 0) continue;
            if (seen + counts[i] >= rank)
            {
                double lower = i == 0 ? 0 : LatencyBoundsMs[i - 1];
                if (i == LatencyBoundsMs.Length) return lower; // open-ended top bucket: report its floor
                double upper = LatencyBoundsMs[i];
                double fraction = (rank - seen) / counts[i];
                return Math.Round(lower + (upper - lower) * fraction, 2);
            }
            seen += counts[i];
        }
        return LatencyBoundsMs[^1];
    }

    private sealed class Bucket
    {
        public long Second = -1;
        public long Total, Allowed, Rejected, Unauthorized;
        public readonly long[] Latency = new long[LatencyBoundsMs.Length + 1];
        public readonly Dictionary<string, TenantCount> Tenants = new(StringComparer.Ordinal);

        public void EnsureSecond(long second)
        {
            if (Second == second) return;
            Second = second;
            Total = Allowed = Rejected = Unauthorized = 0;
            Array.Clear(Latency);
            Tenants.Clear();
        }
    }

    private sealed class TenantCount(string plan)
    {
        public string Plan { get; } = plan;
        public long Requests;
        public long Rejected;
    }
}

public sealed record LiveStatsSnapshot(
    string Instance,
    string Store,
    DateTimeOffset Timestamp,
    long UptimeSeconds,
    long RequestsPerSecond,
    long AllowedPerSecond,
    long RejectedPerSecond,
    double AverageRps10s,
    long TotalRequests,
    long TotalAllowed,
    long TotalRejected,
    LatencyStat LatencyMs,
    IReadOnlyList<TenantStat> TopTenants,
    IReadOnlyList<SeriesPoint> Series);

public sealed record LatencyStat(double P50, double P95, double P99);

/// <summary>Requests over the last 60 s for one tenant.</summary>
public sealed record TenantStat(string Tenant, string Plan, long Requests, long Rejected, double Rps);

/// <summary>One completed second: unix time and counts.</summary>
public sealed record SeriesPoint(long T, long Allowed, long Rejected, long Unauthorized);
