# Deploying Sluice to Render with Upstash Redis (free)

This runs a public demo of Sluice for $0:

```
visitor ──HTTPS──▶ sluice-gateway (Render, free) ──HTTPS──▶ sluice-demo-backend (Render, free)
                          │
                          └──TLS──▶ Upstash Redis (free tier): shared rate-limit state
```

It's **one** gateway instance. The multi-instance behaviour (three gateways sharing one limit) is
demonstrated locally with `docker compose` and proven by the test suite. See the README.

> ⚠️ **Never load test the deployed services.** Free tiers are not built for it, and it would burn
> through your monthly allowance. Load tests run locally only (`docker compose --profile loadtest run --rm k6`).

## What you need

- A GitHub account with this repository.
- About 15 minutes. Both Render and Upstash let you sign up with GitHub.

## 1. Create the Redis database on Upstash

1. Go to <https://upstash.com> and sign in with GitHub.
2. **Create Database** → **Redis**.
   - **Name:** `sluice`
   - **Type / region:** pick the AWS region closest to your Render region. The Blueprint uses
     Render's **Oregon** region, so pick **us-west-2 (Oregon)**. If you change one, change both.
     Keeping them close keeps each rate-limit check to a few milliseconds.
   - Leave **TLS** enabled.
3. Build the connection URL. It must start with **`rediss://`** (two s's, meaning TLS):
   ```
   rediss://default:YOUR_PASSWORD@your-db-12345.upstash.io:6379
   ```
   - The **host** is the database's **Endpoint**, and the **password** is its **Token** (use the
     copy icon, because the page shows it masked as `••••`).

   > ⚠️ **The common trap:** Upstash's page shows `redis-cli --tls -u redis://default:...`. That
   > URL starts with **`redis://`** (one s), because `redis-cli` gets its encryption from the separate
   > `--tls` flag. Sluice has no such flag, so you must write **`rediss://`**. With `redis://` the
   > connection is unencrypted, Upstash rejects it, and `/health` reports "Redis unreachable". The
   > gateway keeps working on its in-memory fallback, so nothing else looks wrong.

   Treat the URL as a password: don't commit it, and don't paste it anywhere public. If it leaks,
   use **Reset Password** in the database's settings and update Render.

## 2. Create the services on Render

1. Go to <https://render.com> and sign in with GitHub. Allow access to the `sluice-gateway` repository.
2. **New** → **Blueprint** → select the repository. Render reads [`render.yaml`](../render.yaml)
   and shows two free web services: `sluice-demo-backend` and `sluice-gateway`.
3. Render asks for **`ConnectionStrings__Redis`**: paste the `rediss://` URL from step 1.
4. **Apply**. The first build takes several minutes for each service (the .NET SDK image is large).

### Check the backend address

Once both services are live, open `sluice-demo-backend` in the Render dashboard and look at its URL.
- **If it is `https://sluice-demo-backend.onrender.com`:** nothing to do.
- **If Render added a suffix** (e.g. `sluice-demo-backend-x7k2.onrender.com`): open
  `sluice-gateway` → **Environment**, set
  `ReverseProxy__Clusters__demo__Destinations__demo-1__Address` to that URL with a trailing `/`,
  and save. Render redeploys automatically.

## 3. Try it

Replace the host with your gateway's URL. The first request after a quiet period can take up to
a minute while the services wake up.

```powershell
$gw = "https://sluice-gateway.onrender.com"

# Health: rate-limit store should say Redis reachable, backends 1/1 available
Invoke-RestMethod "$gw/health" | ConvertTo-Json -Depth 5

# 401 without a key
curl.exe -i "$gw/api/hello"

# 200 with rate-limit headers
curl.exe -i -H "X-Api-Key: pro-key-456" "$gw/api/hello"

# Free plan (10/min, sliding window): 10 × 200 then 429 with Retry-After
1..12 | ForEach-Object { curl.exe -s -o NUL -w "%{http_code} " -H "X-Api-Key: free-key-123" "$gw/reports/daily" }
```

Bash equivalent:

```bash
gw=https://sluice-gateway.onrender.com
for i in $(seq 1 12); do curl -s -o /dev/null -w "%{http_code} " -H "X-Api-Key: free-key-123" "$gw/reports/daily"; done
```

The live dashboard is at **`$gw/dashboard`**. Open it, run the loop above, and watch the rejections appear.

## How the configuration works

Everything is set through environment variables in [`render.yaml`](../render.yaml). No code differs
between local and Render:

| Variable | Value on Render | Why |
|---|---|---|
| `RateLimiting__Store` | `Redis` | Shared state in Upstash |
| `ConnectionStrings__Redis` | your `rediss://` URL (secret) | Sluice accepts provider URLs directly |
| `Telemetry__PrometheusEnabled` | `false` | Don't expose raw metrics publicly |
| `BackendResilience__Timeout` | `00:01:30` | A sleeping backend needs time to wake, so wait instead of answering 504 |
| `ReverseProxy__Clusters__demo__HealthCheck__Active__Timeout` | `00:01:30` | Same, for YARP's health probe |
| `PORT` | `8080` | Tells Render which port the container listens on |

### Using your own API keys

The demo keys (`free-key-123`, ...) come from `appsettings.json` and are public on GitHub, which is
fine for a demo. To use private keys on your deployment, override them in the gateway's environment:

```
RateLimiting__Tenants__0__ApiKey = <new key for acme-free>
RateLimiting__Tenants__1__ApiKey = <new key for globex-pro>
RateLimiting__Tenants__2__ApiKey = <new key for initech-enterprise>
```

## Free tier behaviour

| | Effect |
|---|---|
| **Sleep after ~15 min idle** | The next request waits ~30–60 s while the gateway (and then the backend) start |
| **Monthly free hours** | Shared by all your free services; only time awake counts, so occasional demos fit easily |
| **512 MB RAM, shared CPU** | Plenty for a demo; latency numbers from here mean nothing, so use the local benchmark |
| **Upstash free tier** | Limited commands per month; each rate-limited request uses about one |
| **Redis unreachable** | The gateway keeps working by falling back to its in-memory limiter, and `/health` shows Degraded |

## Troubleshooting

| Symptom | Fix |
|---|---|
| `/health` shows `rate-limit-store: Degraded`, "Redis unreachable" | Check `ConnectionStrings__Redis`. It must start with `rediss://` (not `redis://`, not the `https://` REST URL) and include the real password, not `****` |
| First request after a quiet period is slow (~30–60 s) | Expected: both free services are waking. Safe requests are retried while the backend starts, so it shows as a delay rather than an error |
| `/health` shows `backends: Degraded` or requests return 503 | The backend is waking up; retry after a minute. If it persists, check the backend address (step 2) |
| Build fails on Render | Open the deploy logs. Both Dockerfiles build from the repository root (`dockerContext: .`) |
| Dashboard says "offline, retrying" | Usually a cold start; reload after the gateway is up |
