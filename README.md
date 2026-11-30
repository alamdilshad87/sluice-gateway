# Sluice

**A distributed, per-tenant rate-limiting API gateway for .NET.**

[![CI](https://github.com/alamdilshad87/sluice-gateway/actions/workflows/ci.yml/badge.svg)](https://github.com/alamdilshad87/sluice-gateway/actions/workflows/ci.yml)

**Live demo:** [sluice-gateway.onrender.com/dashboard](https://sluice-gateway.onrender.com/dashboard)
(free hosting: the first load after a quiet period takes up to a minute while it wakes). Send traffic with:

```bash
curl -i -H "X-Api-Key: free-key-123" https://sluice-gateway.onrender.com/reports/daily   # 10/min, then 429
```

Sluice is a reverse-proxy API gateway in **.NET 10 + YARP** that enforces **per-tenant rate limits across
many gateway instances**, using **atomic Redis Lua scripts**. It keeps working when Redis does not:
it falls back to local limiting, or fails open or closed, as configured. Backends are protected
with **Polly circuit breakers**, everything is measured with **OpenTelemetry**, and a built-in
**live dashboard** streams traffic over **SignalR**.

> Run three gateways behind a round-robin load balancer and a Free tenant still gets
> exactly 10 requests per minute in total, not 10 per instance. The integration tests and the k6
> load test both prove this.

![Sluice live dashboard during a load test: requests per second, allowed vs rejected traffic and top tenants](docs/images/dashboard.png)

<sub>The built-in dashboard during a k6 load test: one of three gateway instances, sharing limits through Redis.</sub>

---

## Features

| Area | What it does |
|---|---|
| **Proxy** | YARP reverse proxy; routes, clusters, load balancing and health probes from `appsettings.json` |
| **Tenants** | `X-Api-Key` → tenant → plan (`Free` 10/min, `Pro` 100/min, `Enterprise` 1000/min), hot-reloadable |
| **Algorithms** | **Token bucket** (bursty, smooth refill) and **sliding-window log** (exact, no boundary bursts), chosen **per route** |
| **Distributed** | Redis store: one Lua script per check = atomic read-check-update in a single round trip |
| **Standard headers** | `X-RateLimit-Limit` / `-Remaining` / `-Reset`, `429` + `Retry-After`, RFC 7807 problem JSON |
| **Redis outage** | 250 ms timeout, 5 s cooldown, then `FallbackToLocal`, `FailOpen` or `FailClosed`; auto-recovers |
| **Backend resilience** | Per-destination Polly circuit breaker + timeout (open → `503` fast-fail, slow → `504`); YARP active + passive health checks |
| **Health** | `/health` (JSON, Redis + backends), `/health/live` (liveness) |
| **Metrics** | OpenTelemetry: requests by tenant/route/outcome, latency histograms per tenant, store latency → Prometheus `/metrics` or OTLP |
| **Dashboard** | `/dashboard`: live req/s, allowed vs rejected chart, p50/p95/p99, top tenants (SignalR push every second) |
| **Proof** | 114 tests incl. real Redis via Testcontainers and 3 gateway instances sharing it; k6 load test; GitHub Actions CI |

## Architecture

```mermaid
flowchart LR
    C[Clients<br/>X-Api-Key] --> LB[nginx<br/>round-robin]
    LB --> G1[Gateway 1]
    LB --> G2[Gateway 2]
    LB --> G3[Gateway 3]
    G1 & G2 & G3 <-->|EVALSHA Lua<br/>1 round trip| R[(Redis<br/>shared counters)]
    G1 & G2 & G3 -->|YARP + Polly<br/>breaker per destination| B1[Backend 1]
    G1 & G2 & G3 --> B2[Backend 2]
    G1 & G2 & G3 -.->|/metrics| P[Prometheus / OTLP]
    D[Browser<br/>/dashboard] <-.->|SignalR| G1
```

Inside one gateway, a proxied request goes through this pipeline:

```mermaid
sequenceDiagram
    participant Client
    participant Telemetry as TelemetryMiddleware
    participant Limit as RateLimitMiddleware
    participant Store as IRateLimitStore<br/>(Resilient → Redis | in-memory)
    participant Yarp as YARP LB + Polly
    participant Backend
    Client->>Telemetry: GET /api/items/1 (X-Api-Key)
    Telemetry->>Limit: start timer
    Limit->>Limit: resolve tenant + plan (401 if unknown)
    Limit->>Store: AcquireAsync(tenant:route, rule)
    Store-->>Limit: allowed? remaining, reset, retry-after
    alt over limit
        Limit-->>Client: 429 + Retry-After (backend never touched)
    else allowed
        Limit->>Yarp: forward
        Yarp->>Backend: request (timeout, circuit breaker)
        Backend-->>Client: response + X-RateLimit-* headers
    end
    Telemetry->>Telemetry: record metrics + live stats
```

**Projects**

```
src/Sluice.RateLimiting   Rate-limiting core. No ASP.NET dependency: algorithms, stores, tenants.
src/Sluice.Gateway        ASP.NET Core host: YARP, middleware, resilience, health, telemetry, dashboard.
samples/DemoBackend       Upstream service with /api, /reports, /health, /api/slow, /api/flaky.
tests/Sluice.Tests        xUnit: algorithms, store contract (in-memory + Redis), integration, distributed.
loadtest/                 k6 script.        deploy/   nginx + Prometheus config.
```

## Quick start

**Option A: single instance, no Docker** (in-memory store):

```powershell
dotnet run --project samples/DemoBackend   # http://localhost:5100
dotnet run --project src/Sluice.Gateway    # http://localhost:5000
```

**Option B: the distributed setup** (3 gateways, Redis, nginx, 2 backends):

```powershell
docker compose up --build -d
```

Then open **http://localhost:8080/dashboard**. Each gateway also listens on its own port: 5001, 5002 and 5003.

### Try it

```bash
# 401: no key
curl -i http://localhost:8080/api/hello

# 200 with rate-limit headers
curl -i -H "X-Api-Key: pro-key-456" http://localhost:8080/api/hello
#   X-RateLimit-Limit: 100
#   X-RateLimit-Remaining: 99
#   X-RateLimit-Reset: 1

# Free plan, sliding window: 10 x 200, then 429 + Retry-After, across all 3 gateways
for i in $(seq 1 12); do curl -s -o /dev/null -w "%{http_code} " -H "X-Api-Key: free-key-123" http://localhost:8080/reports/daily; done

# Circuit breaker: a backend failing 100% of the time → 500s, then fast 503s
for i in $(seq 1 15); do curl -s -o /dev/null -w "%{http_code} " -H "X-Api-Key: enterprise-key-789" "http://localhost:8080/api/flaky?failRate=1"; done

# Redis outage: limits keep working (per instance), /health reports Degraded
docker compose stop redis && curl -s http://localhost:8080/health
docker compose start redis
```

## How the rate limiting works

Every check is `IRateLimitStore.AcquireAsync(key, rule)`, where the key is `tenant:route`. Limits are
therefore per tenant **per route**. A route picks its algorithm with YARP route metadata:

```json
"reports": {
  "ClusterId": "demo",
  "Match": { "Path": "/reports/{**catch-all}" },
  "Metadata": { "RateLimitAlgorithm": "SlidingWindow" }
}
```

| | Token bucket | Sliding-window log |
|---|---|---|
| Model | Bucket of `Limit` tokens, refilled continuously at `Limit / Window` | Timestamps of admitted requests; admit if fewer than `Limit` in the last `Window` |
| Bursts | Allows a burst of `Limit`, then a steady rate | Never more than `Limit` in **any** rolling window |
| Redis | `HASH {tokens, ts}` + `PEXPIRE` | `ZSET` scored by time, `ZREMRANGEBYSCORE` + `ZCARD` + `ZADD` |
| Memory | O(1) per key | O(Limit) per key |
| Good for | APIs that tolerate bursts | Strict quotas (reports, exports, paid calls) |

**Why Lua?** If you read the counter, decide and then write back as separate commands, two gateway
instances can both read "9 used" and both admit the 10th request. A Lua script runs atomically on
the Redis server, so the whole check is one indivisible step and costs one network round trip. The
in-memory store runs **the same math** (`Algorithms/`) under a per-key lock, and a shared
**contract test suite runs against both stores**, so they provably return the same answers,
including `Retry-After` and `Reset`.

**Time** comes from .NET's `TimeProvider`, so every algorithm test runs on a `FakeTimeProvider`
with no sleeps. Gateways pass their own clock to Redis, so keep hosts NTP-synced. A test with two
gateways whose clocks are 3 s apart shows that skew can't cause negative tokens or over-admission.

## Resilience

| Failure | Behaviour |
|---|---|
| Redis slow (> 250 ms) or down | Marked unavailable for 5 s, then retried; the first success switches back |
| … policy `FallbackToLocal` (default) | Each instance limits locally at `Limit × FallbackLimitFactor` (set `1/N` for N instances) |
| … policy `FailOpen` | Admit everything (availability first) |
| … policy `FailClosed` | `503` + `Retry-After` for everything (strictness first) |
| Backend returns 5xx / times out repeatedly | Circuit for **that destination** opens: `503` + `Retry-After` immediately, trial call after 15 s |
| Backend slower than 10 s | `504 Gateway Timeout` |
| Backend instance dies | YARP active (`/health` every 10 s) and passive health checks take it out of rotation |
| Backend waking up (502/503/504), *retries enabled* | Safe requests are retried with exponential backoff, waiting out an open circuit, so a slow start shows as latency instead of an error |

**Retries are off by default.** When enabled (`BackendResilience__RetryAttempts`), they apply only to
**safe requests**: `GET`, `HEAD` and `OPTIONS` without a body. A `POST` is never sent twice, because
it may not be idempotent and its body is streamed, not buffered. Timeouts and application errors
(`500`) are not retried either. The hosted demo turns retries on, because free-tier backends sleep
and answer 502/503 while they start.

## Observability

| Metric (OpenTelemetry) | Type | Tags |
|---|---|---|
| `sluice.requests` | counter | `tenant`, `plan`, `route`, `outcome` (`allowed` / `rejected` / `fail_closed` / `unauthorized` / `unlimited`), `http.response.status_code` |
| `sluice.request.duration` | histogram (s) | `tenant`, `route`, `outcome` |
| `sluice.ratelimit.check.duration` | histogram (s) | `source` (`store` / `local_fallback` / `fail_open` / `fail_closed`) |

You also get ASP.NET Core and HttpClient instrumentation. Metrics are exposed for Prometheus at
`/metrics`. Setting the standard `OTEL_EXPORTER_OTLP_ENDPOINT` also exports metrics **and traces**
(including YARP's forwarding spans) over OTLP. `docker compose --profile monitoring up -d` adds
Prometheus at http://localhost:9090.

The **dashboard** (`/dashboard`) gets a snapshot pushed every second from a 60-second ring buffer:
requests/s, allowed vs rejected, latency percentiles, top 5 tenants and the current store state. It
shows **one instance** (named in the header). Use Prometheus for the cluster-wide view. It connects
with WebSockets and skips SignalR's negotiation step, so it works behind a non-sticky load balancer.

## Testing

```powershell
dotnet test
```

| Suite | What it covers |
|---|---|
| `Algorithms/` | Token-bucket and sliding-window math on a `FakeTimeProvider`: refill, rounding, Retry-After, clock skew, and "no window ever exceeds the limit" over randomized arrivals |
| `Stores/RateLimitStoreContractTests` | **One spec, two stores**: in-memory and **real Redis 7** (Testcontainers), including 500 concurrent callers admitting exactly the limit |
| `Stores/ResilientRateLimitStoreTests` | Fallback modes, cooldown, recovery, timeouts, cancellation |
| `Resilience/` | Circuit opens and closes, per-destination isolation, timeouts → 504; retries only for safe methods, including resending a request over a real socket |
| `Integration/` | Full gateway via `WebApplicationFactory` against a real backend: headers, 401/429/503, health, metrics, dashboard, SignalR hub |
| `Integration/DistributedGatewayTests` | **3 gateway hosts + 1 Redis**: exactly 10 Free requests admitted cluster-wide (the in-memory baseline admits 30) |

Redis tests need Docker. **Without Docker they skip instead of failing**, so `dotnet test` stays
green on any machine. CI sets `REQUIRE_DOCKER=true`, so there they must run.

## Load test

```powershell
docker compose up --build -d
docker compose --profile loadtest run --rm k6           # 60 s; set DURATION=120s for longer
```

The [k6 script](loadtest/gateway-load.js) drives all three tenants at different rates through nginx,
which spreads requests over the 3 gateways. Its thresholds **fail the run if any tenant gets more
than its plan allows cluster-wide**, or if rejections become slow. The results are written to
`loadtest/results/summary.md` (a table ready to paste below) and `summary.json`.

> ⚠️ Load tests are run **locally only**. Never point them at free-tier hosting.

### Benchmark results

A 60-second run of the k6 script against the full Docker Compose stack: 3 gateways behind nginx,
sharing one Redis, in front of 2 demo backends.

**Machine:** laptop with an Intel Core i7-10510U (4 cores / 8 threads) and 16 GB RAM, Windows 11,
Docker Desktop 29.9 (8 CPUs / 7.6 GB for the Docker VM). The load generator ran on the same machine.

| Tenant | Plan | Algorithm | Offered req/s | Sent | Allowed | Rejected (429) | Most a correct limiter may allow |
|---|---|---|---:|---:|---:|---:|---|
| acme-free | Free (10/min) | Sliding window | 5 | 301 | **10** | 291 | ≤ 11 ✅ |
| globex-pro | Pro (100/min) | Token bucket | 10 | 601 | **199** | 402 | ≤ 201 ✅ |
| initech-enterprise | Enterprise (1000/min) | Token bucket | 40 | 2401 | **1998** | 403 | ≤ 2001 ✅ |

| Latency (ms) | median | p95 | p99 |
|---|---:|---:|---:|
| Allowed (gateway + Redis + backend) | 2.8 | 6.2 | 9.0 |
| Rejected (gateway + Redis only) | 2.1 | 4.9 | 5.8 |

**What this shows:** although nginx spreads every tenant's requests over three separate gateway
processes, each tenant got exactly its plan's worth:
- **Free:** 10 in the sliding window.
- **Token-bucket plans:** a full bucket plus one minute of refill.

Without Redis, the same setup would have let each instance admit the full limit, so 3× as much.
Rejections are cheap because they never reach a backend.

These are local numbers from a laptop, for comparison between changes, not production capacity
figures.

## Configuration

Every setting can be overridden with environment variables (`Section__Key`). Examples:

| Setting | Env var | Default |
|---|---|---|
| Store | `RateLimiting__Store` | `InMemory` (`Redis` in compose) |
| Redis connection | `ConnectionStrings__Redis` | `localhost:6379` |
| Redis key prefix | `RateLimiting__RedisKeyPrefix` | `rl` |
| Failure mode | `RateLimiting__Resilience__FailureMode` | `FallbackToLocal` |
| Redis op timeout | `RateLimiting__Resilience__OperationTimeout` | `00:00:00.250` |
| Fallback limit factor | `RateLimiting__Resilience__FallbackLimitFactor` | `1.0` |
| Plans | `RateLimiting__Plans__Pro__Limit`, `…__Window` | 10 / 100 / 1000 per minute |
| Tenants | `RateLimiting__Tenants__0__Id`, `…__ApiKey`, `…__Plan` | 3 demo tenants |
| Backend timeout / breaker | `BackendResilience__Timeout`, `…__FailureRatio`, `…__BreakDuration` | 10 s, 0.5, 15 s |
| Backend retries (safe requests) | `BackendResilience__RetryAttempts`, `…__RetryBaseDelay`, `…__RetryMaxDelay` | off (0), 1 s, 8 s |
| Dashboard / Prometheus | `Telemetry__DashboardEnabled`, `Telemetry__PrometheusEnabled` | `true` |
| Instance name | `Telemetry__InstanceName` | machine name |
| OTLP export | `OTEL_EXPORTER_OTLP_ENDPOINT` | off |

## Design decisions and trade-offs

- **Limiting runs inside the YARP pipeline**, after route matching. The route's metadata picks the
  algorithm, and over-limit requests are rejected before load balancing or any backend work.
- **Sliding-window log over sliding-window counter:** it is exact, at the cost of O(limit) memory
  per key. The approximate counter would be the choice for very high limits.
- **The core library has no ASP.NET dependency** (`Sluice.RateLimiting`), so the same limiter could
  sit in a worker, a gRPC service or a different proxy.
- **Fail-safe defaults:** a Redis outage degrades to per-instance limits rather than taking the API
  down, and the trade-off is explicit and configurable.
- **Per-destination circuit breakers:** a single unhealthy backend instance is isolated. YARP's
  health probes share the breaker, so a probe counts as a sampled call.
- **Known limitations:** the dashboard is per instance; API keys live in configuration (a real
  system would use a secret store or database); `Retry-After` for an open circuit reports the full
  break duration (Polly 8.4 doesn't expose the time remaining).

## Deployment

**Live:** <https://sluice-gateway.onrender.com> (dashboard at `/dashboard`, health at `/health`).

Sluice deploys for free to **Render** (one gateway and the demo backend) with **Upstash Redis**
holding the shared rate-limit state. The [`render.yaml`](render.yaml) Blueprint sets everything up
from this repository. You only paste the Upstash `rediss://` URL when Render asks for it. Step by
step: **[docs/deploy-render.md](docs/deploy-render.md)**.

The hosted demo is a single instance. The multi-instance behaviour runs locally with
`docker compose`, and the test suite and the benchmark above prove it.

> Free services sleep when idle, so the first request after a while takes about a minute.
> Load tests are never run against the hosted demo.
