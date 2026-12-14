# BookingEngine

A .NET 11 / .NET Aspire application featuring an API service, PostgreSQL persistence (`bookingdb`) with Entity Framework Core and an outbox pattern (`outbox_messages`), real-time SignalR broadcasts (`BookingsHub`), and a background outbox worker (`BookingEngine.Worker`).

## Solution Structure

- `src/BookingEngine.AppHost` — .NET Aspire orchestration host (`postgres`, `bookingdb`, `redis`, `api`, and `worker`).
- `src/BookingEngine.Api` — ASP.NET Core API exposing booking endpoints (`POST /api/bookings`) and SignalR hub `/hubs/bookings`.
- `src/BookingEngine.Worker` — Background worker polling `outbox_messages` in `bookingdb` and broadcasting updates.

## Running Locally with .NET Aspire

From the repository root:

```bash
dotnet run --project src/BookingEngine.AppHost
```

### Local URLs

| Purpose | URL | Notes |
| --- | --- | --- |
| Tenant dashboard | <https://localhost:7046/dashboard/> | The Aspire `api` resource also provides a **Tenant dashboard** link. |
| Booking page | <https://localhost:7046/booking/?tenantId=d0fc74b9-73c3-4c84-8387-02dd5f63f134&resourceId=df35ed76-519b-44ef-a80e-853d5a9d0363&date=2026-12-02&slotMinutes=30> | The Aspire `api` resource also provides a **Booking page** link to `/booking/`. The sample IDs are from the current `bookingengine-postgres-data` volume and will change if it is reset; open a resource's **Open booking page** link in the dashboard for a current URL. |
| API health | <https://localhost:7046/health> | The HTTP listener at <http://localhost:5011/> redirects to HTTPS. |
| Aspire dashboard | <https://localhost:17173/> | This is the current AppHost dashboard port; Aspire can assign another port in a different launch configuration. Use the `api` resource links for app pages, not this dashboard's URL paths. |

The named links appear in the Aspire dashboard after the AppHost is restarted.

The local PostgreSQL and Redis containers use Aspire's persistent lifetime, so they keep running after the AppHost stops. PostgreSQL stores its data in the named Docker volume `bookingengine-postgres-data`, so the `bookingdb` database survives container recreation. To reset local development data, find the Postgres container with `docker ps -a --filter volume=bookingengine-postgres-data`, remove it with `docker rm -f <postgres-container-id>`, then remove the volume with `docker volume rm bookingengine-postgres-data`.

The API and outbox worker retry transient PostgreSQL failures up to three times, with a five-second maximum delay. Booking creation verifies whether its row committed before retrying an ambiguous commit, so a saved booking is not reported as a slot conflict; availability replacement repeats the full replacement transaction, and the worker retries its current batch.

Booking creation also repeats its `Idempotency-Key` lookup after taking the per-resource lock. Concurrent requests for one resource with the same key and payload therefore return the saved booking (one `201`, the others `200`), and a retry that missed its own commit returns that booking too. The booking page keeps its key after a server error (5xx) and discards it after a 4xx, so submitting again replays a booking that was saved.

### Public API rate limits

`GET /api/availability/slots` allows a burst of 120 requests and refills at 120 requests per minute. `POST /api/bookings` allows a burst of 10 and refills at 10 per minute. Both use separate token buckets keyed by the connection address (IPv6 addresses are grouped by `/64`) and are enforced independently in each API pod; with 2–5 pods, the cluster-wide capacity is 2–5 times the configured limit. Forwarded headers are not used, so clients behind a future proxy will share its connection-address bucket until trusted proxy handling is configured.

The limits are configurable with `RateLimiting__Enabled` (default `true`), `RateLimiting__SlotLookupPermitLimit` (120), `RateLimiting__BookingCreatePermitLimit` (10), and `RateLimiting__WindowSeconds` (60). Set `RateLimiting__Enabled=false` to disable both policies. Rejected requests return 429 ProblemDetails and `Retry-After`; the booking page displays the problem detail in its existing error banner. See [`docs/CONFIGURATION.md`](docs/CONFIGURATION.md) for the settings.

### Health endpoints

`/alive` is the process-only liveness check and returns `Healthy` while the API can respond; the Docker healthcheck and Kubernetes liveness probe use it. `/health` is readiness: it runs `SELECT 1` against PostgreSQL with a three-second timeout and pings Redis when Redis is configured. A PostgreSQL failure returns 503 `Unhealthy`; a Redis-only failure returns 200 `Degraded`, so booking remains available while live updates are impaired. Kubernetes uses `/health` for readiness to remove API pods from the Service when PostgreSQL is unavailable without restarting them.

### Booking page (Development)

Open `https://localhost:7046/booking/` with the development tenant and resource IDs from the API startup logs:

```text
https://localhost:7046/booking/?tenantId=<tenant-guid>&resourceId=<resource-guid>&date=2026-11-28&slotMinutes=30&resourceName=Test%20Meeting%20Room
```

`date` is optional and defaults to today in the browser's local time zone. `/bookings` redirects to `/booking/` and keeps the query string. The page requests availability with the tenant header, submits bookings to `POST /api/bookings`, and subscribes to tenant-scoped `/hubs/bookings` updates. Its local SignalR browser client is served from `wwwroot`; no CDN is required.

For this Development-only setup, create an unsigned JWT in the browser console and append it as a URL fragment. The example includes a 10-minute `exp` value for display, but the API does not enforce expiration for unsigned Development tokens; use this only for local testing. Replace the tenant ID with the same value used in the page URL:

```javascript
const encode = value => btoa(JSON.stringify(value)).replace(/=/g, "").replace(/\+/g, "-").replace(/\//g, "_");
const token = `${encode({ alg: "none", typ: "JWT" })}.${encode({ sub: "f5dd9e7e-7dc7-4e8c-89e2-0fcbe401fe64", tenant_id: "<tenant-guid>", role: "Admin", exp: Math.floor(Date.now() / 1000) + 600 })}.`;
const page = new URL("https://localhost:7046/booking/");
page.search = "?tenantId=<tenant-guid>&resourceId=<resource-guid>";
page.hash = `access_token=${encodeURIComponent(token)}`;
window.location.href = page.toString();
```

Development startup seeds user `f5dd9e7e-7dc7-4e8c-89e2-0fcbe401fe64` as an active `Admin` member of the test tenant, including on an already-seeded database. The page stores the token in `sessionStorage` and immediately removes the fragment from the address bar.

### Tenant dashboard

Open `https://localhost:7046/dashboard/` and paste an issued access token. The dashboard reads the tenant ID from the token; the API still verifies its tenant claim and active membership. You can also use a token fragment:

```text
https://localhost:7046/dashboard/#access_token=<url-encoded-jwt>
```

The dashboard lists tenant bookings and resources, pages through bookings with **Load more**, and refreshes the first page when SignalR sends an update. Members can read; Admins can cancel bookings until their start time, create and edit/deactivate resources, and replace weekly availability. Cancellation is idempotent and records the reason, time and acting user. The API uses the role on the active membership row, not the token's `role` claim.

Dashboard tokens stay in `sessionStorage` (or briefly in the URL fragment during sign-in, which the page removes). The page shows the time remaining from `exp` for display only, warns at five minutes, and lets a user validate and replace a token without losing filters or the active tab. Expiry or any 401 returns to sign-in; a 403 rechecks `/api/dashboard/session` and updates role-gated controls when the membership remains active. Member and token provisioning remain on the key-protected `/admin` API. Existing hub connections for deactivated members can continue until their token expires; use short token lifetimes, and the hub closes connections at authentication expiry. See [`docs/DASHBOARD.md`](docs/DASHBOARD.md) for routes and operational details.

Open an active resource's **Open booking page** link from the dashboard to carry its tenant and resource IDs to the booking page; in the same tab, the member token enables live booking updates. The booking page provides a return link for signed-in members and for invalid booking URLs.

Unsigned tokens are accepted only when the API runs in the `Development` environment **and** `Auth:AllowUnsignedDevTokens` is `true`. The AppHost (run mode only) and the API's `launchSettings.json` profiles set `Auth__AllowUnsignedDevTokens=true`; nothing else does. In that mode signature, issuer, audience and expiry are not checked, so it is not a real sign-in.

In every other case the API validates tokens strictly (HMAC-SHA256 signature, issuer, audience, expiry with 30 seconds of clock skew) and refuses to start unless these settings are present:

| Setting | Environment variable | Notes |
| --- | --- | --- |
| `Jwt:SigningKey` | `Jwt__SigningKey` | At least 32 bytes; keep it in a secret store |
| `Jwt:Issuer` | `Jwt__Issuer` | Must match the token's `iss` |
| `Jwt:Audience` | `Jwt__Audience` | Must match the token's `aud` |

Setting `Auth:AllowUnsignedDevTokens=true` outside `Development` also stops the API at startup. `/api/bookings` and `/api/availability/slots` stay anonymous (tenant header only); `/api/dashboard` and `/hubs/bookings` require a valid token and an active membership in the tenant named by `X-Tenant-Id`.

EF Core migrations run at startup in `Development` (where test data is also seeded). Elsewhere they run only when `Database:ApplyMigrationsOnStartup` is `true`, and no test data is seeded. `k8s-deployment.yaml` runs the API as `Production` with that setting on and reads the three JWT settings from the `booking-engine-secrets` Secret (`jwt-signing-key`, `jwt-issuer`, `jwt-audience`); `deploy.sh` stops if any of them is missing.

For first use outside Development, provision tenants, resources, weekly availability, members and tokens through the key-protected `/admin` API. The operator-only `booking-engine-secrets/admin-api-key` is optional at deploy time; when set it must be at least 32 bytes. See [`docs/FIRST_USE_PROVISIONING.md`](docs/FIRST_USE_PROVISIONING.md) and run `scripts/bootstrap-tenant.sh` from a private loopback port-forward. The public Ingress blocks `/admin` and `/internal`.

Before starting Aspire, configure the shared internal broadcast key as an AppHost user secret. If you previously used `Parameters:internal-broadcast-key`, set the value under the new parameter name because Aspire no longer reads the old key:

```bash
dotnet user-secrets set "Parameters:internal-broadcast-api-key" "<shared-secret>" --project src/BookingEngine.AppHost
```

Aspire passes this secret to both the API and worker. The worker uses `https+http://api` service discovery by default; when running it outside Aspire, set `InternalBroadcast__BaseUrl` to the absolute HTTP or HTTPS API URL. Configure the same `InternalBroadcast__ApiKey` value on the API and worker.

Aspire also provides a Redis resource to the API for the SignalR backplane. Standalone API deployments can leave Redis unconfigured to use the in-process SignalR manager, or set `ConnectionStrings__redis` to a Redis connection string. Kubernetes uses the in-namespace `redis-service` for local development; secure and operate Redis as a managed service before using this setup in production. The backplane relays events across API replicas, but Redis Pub/Sub does not retain events for disconnected clients. The nginx ingress uses cookie affinity for SignalR negotiation and transport requests; configure equivalent affinity when using another ingress or load balancer.