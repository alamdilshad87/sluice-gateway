// k6 load test for Sluice, the distributed rate-limiting gateway.
//
// Run against the local docker-compose stack (3 gateways behind nginx, shared Redis):
//   docker compose up --build -d
//   docker compose --profile loadtest run --rm k6
//   DURATION=120s docker compose --profile loadtest run --rm k6
//
// LOCAL ONLY. Never point this at a free-tier host (Oracle, Render, Upstash...): it is
// deliberately abusive traffic and would breach their terms and burn your quota.
//
// What it proves:
//   1. Correctness under load: each tenant's admitted count stays within its plan limit
//      cluster-wide, even though nginx spreads its requests over 3 gateway instances.
//   2. Cost of rejection: 429s are answered by the gateway without touching a backend, so they are fast.
//   3. Overhead: latency of allowed requests through gateway + Redis + backend.

import http from "k6/http";
import { check } from "k6";
import { Counter, Trend } from "k6/metrics";

const BASE_URL = __ENV.BASE_URL || "http://localhost:8080";
const DURATION = __ENV.DURATION || "60s";
const durationSeconds = parseDuration(DURATION);

// Tenants and plans from src/Sluice.Gateway/appsettings.json.
const TENANTS = {
  "acme-free": { key: "free-key-123", plan: "Free", limit: 10, path: "/reports/daily", algorithm: "SlidingWindow", rate: 5 },
  "globex-pro": { key: "pro-key-456", plan: "Pro", limit: 100, path: "/api/items/42", algorithm: "TokenBucket", rate: 10 },
  "initech-enterprise": { key: "enterprise-key-789", plan: "Enterprise", limit: 1000, path: "/api/hello", algorithm: "TokenBucket", rate: 40 },
};

// Most a correct cluster-wide limiter may admit in the test window (+1 for timing slack at the edges).
function maxAllowed(t) {
  const windows = durationSeconds / 60;
  return t.algorithm === "TokenBucket"
    ? Math.floor(t.limit + t.limit * windows) + 1 // full bucket + continuous refill
    : t.limit * Math.ceil(windows) + 1;           // at most `limit` per rolling minute
}

const allowed = new Counter("allowed");
const rejected = new Counter("rejected");
const unexpected = new Counter("unexpected_status");
const latencyAllowed = new Trend("latency_allowed", true);
const latencyRejected = new Trend("latency_rejected", true);

const scenarios = {};
const thresholds = {
  checks: ["rate>0.99"],
  unexpected_status: ["count==0"],
  // Rejections never reach a backend, so they must be cheap.
  latency_rejected: ["p(95)<50"],
  latency_allowed: ["p(95)<200"],
};

for (const [tenant, t] of Object.entries(TENANTS)) {
  scenarios[tenant] = {
    executor: "constant-arrival-rate",
    rate: t.rate,
    timeUnit: "1s",
    duration: DURATION,
    preAllocatedVUs: Math.max(5, t.rate),
    maxVUs: t.rate * 4,
    exec: "tenantTraffic",
    env: { TENANT: tenant },
    tags: { tenant },
  };
  thresholds[`allowed{tenant:${tenant}}`] = [`count<=${maxAllowed(t)}`];
  thresholds[`rejected{tenant:${tenant}}`] = ["count>=0"]; // listed so it appears in the summary
}

scenarios.unauthenticated = {
  executor: "constant-arrival-rate",
  rate: 2,
  timeUnit: "1s",
  duration: DURATION,
  preAllocatedVUs: 2,
  exec: "anonymousTraffic",
  tags: { tenant: "anonymous" },
};

export const options = {
  scenarios,
  thresholds,
  summaryTrendStats: ["avg", "med", "p(95)", "p(99)", "max"],
  discardResponseBodies: true,
};

export function tenantTraffic() {
  const tenant = __ENV.TENANT;
  const t = TENANTS[tenant];
  const res = http.get(`${BASE_URL}${t.path}`, { headers: { "X-Api-Key": t.key }, tags: { tenant } });

  const ok = check(res, {
    "status is 200 or 429": (r) => r.status === 200 || r.status === 429,
    "has rate limit headers": (r) => r.headers["X-Ratelimit-Limit"] === String(t.limit),
    "429 carries Retry-After": (r) => r.status !== 429 || Number(r.headers["Retry-After"]) > 0,
  });

  if (res.status === 200) {
    allowed.add(1, { tenant });
    latencyAllowed.add(res.timings.duration, { tenant });
  } else if (res.status === 429) {
    rejected.add(1, { tenant });
    latencyRejected.add(res.timings.duration, { tenant });
  }
  if (!ok || (res.status !== 200 && res.status !== 429)) unexpected.add(1, { tenant, status: String(res.status) });
}

export function anonymousTraffic() {
  const res = http.get(`${BASE_URL}/api/hello`, { tags: { tenant: "anonymous" } });
  if (!check(res, { "missing key is 401": (r) => r.status === 401 })) unexpected.add(1, { tenant: "anonymous" });
}

// Writes results/summary.json (raw) and results/summary.md (a table to paste into the README).
export function handleSummary(data) {
  const m = data.metrics;
  const count = (name) => (m[name] ? m[name].values.count : 0);
  const trend = (name, stat) => (m[name] ? m[name].values[stat] : 0);
  const fmt = (n) => (typeof n === "number" ? n.toFixed(1) : n);

  const rows = Object.entries(TENANTS).map(([tenant, t]) => {
    const a = count(`allowed{tenant:${tenant}}`);
    const r = count(`rejected{tenant:${tenant}}`);
    const ok = a <= maxAllowed(t) ? "✅" : "❌";
    return `| ${tenant} | ${t.plan} | ${t.algorithm} | ${t.rate} | ${a + r} | ${a} | ${r} | ≤ ${maxAllowed(t)} ${ok} |`;
  });

  const totalRequests = count("http_reqs");
  const md = [
    `## Load test results`,
    ``,
    `- Duration: ${DURATION}, target: ${BASE_URL} (3 gateways behind nginx, shared Redis)`,
    `- Total requests: ${totalRequests} (${fmt(m.http_reqs.values.rate)} req/s)`,
    ``,
    `| Tenant | Plan | Algorithm | Offered req/s | Sent | Allowed | Rejected (429) | Allowed limit |`,
    `|---|---|---|---:|---:|---:|---:|---|`,
    ...rows,
    ``,
    `| Latency (ms) | median | p95 | p99 | max |`,
    `|---|---:|---:|---:|---:|`,
    `| Allowed (gateway + Redis + backend) | ${fmt(trend("latency_allowed", "med"))} | ${fmt(trend("latency_allowed", "p(95)"))} | ${fmt(trend("latency_allowed", "p(99)"))} | ${fmt(trend("latency_allowed", "max"))} |`,
    `| Rejected (gateway + Redis only) | ${fmt(trend("latency_rejected", "med"))} | ${fmt(trend("latency_rejected", "p(95)"))} | ${fmt(trend("latency_rejected", "p(99)"))} | ${fmt(trend("latency_rejected", "max"))} |`,
    ``,
  ].join("\n");

  return {
    "results/summary.json": JSON.stringify(data, null, 2),
    "results/summary.md": md,
    stdout: md + "\n",
  };
}

function parseDuration(s) {
  const match = /^(\d+)(s|m)$/.exec(s);
  if (!match) throw new Error(`DURATION must look like 60s or 2m, got ${s}`);
  return Number(match[1]) * (match[2] === "m" ? 60 : 1);
}
