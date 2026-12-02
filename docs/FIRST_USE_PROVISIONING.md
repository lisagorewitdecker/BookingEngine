# First-use provisioning

BookingEngine does not seed tenant, resource, schedule, or member data outside `Development`. Use the key-protected `/admin` API to provision a deployment without hand-written SQL. The public booking and availability routes remain tenant-header scoped and do not require a JWT.

## Admin key and access boundary

Every `/admin` route requires `X-Admin-Key` to match `Admin:ApiKey` from the optional `booking-engine-secrets/admin-api-key` Secret key (`Admin__ApiKey` in the API container). The key must be at least 32 UTF-8 bytes. If it is absent, `/admin` returns 401; if a configured key is too short, the API refuses to start. `deploy.sh` warns when this optional key is absent but still deploys.

The public Ingress sends `/admin` and `/internal` to `booking-engine-blocked`, a Service with no selector or endpoints. Run the bootstrap script through its loopback-only `kubectl port-forward`, or use a private `--base-url`; do not expose the admin key through a public host. Keep the key in an approved secret manager. The script reads it from the Kubernetes Secret unless `ADMIN_API_KEY` is supplied in its environment, and does not print it.

## Provisioning routes

Every route below needs the `X-Admin-Key` header. Routes containing `{tenantId}` first resolve that tenant; an unknown tenant returns 404 before the route handler runs.

| Method and route | Purpose | Important behavior |
| --- | --- | --- |
| `POST /admin/tenants` | Create `{ name, slug, ianaTimezone }` | Returns 201; duplicate slug returns 409; invalid slug or unknown IANA timezone returns 400. |
| `GET /admin/tenants` | List tenants | Returns 200. |
| `POST /admin/tenants/{tenantId}/resources` | Create `{ name, resourceType, capacity, bufferMinutesAfter }` | `resourceType` is `Room`, `Equipment`, or `Specialist`; unknown tenant returns 404. |
| `PUT /admin/tenants/{tenantId}/resources/{resourceId}/availability` | Replace `{ windows: [...] }` | Each window has `dayOfWeek`, `startLocalTime`, and `endLocalTime`; overlaps and end-at-or-before-start return 400 without changing the prior schedule. An empty list clears it. |
| `POST /admin/tenants/{tenantId}/members` | Create or update `{ userId?, role, isActive }` | A missing user ID is generated; roles are `Admin` or `Member`; repeated user IDs update the existing membership. |
| `POST /admin/tenants/{tenantId}/tokens` | Issue `{ userId, lifetimeMinutes? }` | Only an active membership gets a token; default lifetime is 60 minutes and the allowed range is 1–1440 minutes. |

Missing, wrong, and unconfigured admin keys return 401 before tenant lookup. Tokens are signed with HS256 using the same signing key, issuer, and audience as normal API validation. If no signing key is configured, token issuance returns 503.

## Claims and authorization

Issued JWTs contain standard `iss`, `aud`, `iat`, `nbf`, `exp`, and `jti` claims, plus:

| Claim | Meaning |
| --- | --- |
| `sub` | User GUID |
| `tenant_id` | Tenant GUID |
| `role` | Informational `Admin` or `Member` value from issuance time |

`TenantMember` requires a valid token, a matching tenant claim, and an active `tenant_memberships` row for the GUID subject and requested tenant. `TenantAdmin` additionally requires the membership row's current role to be `Admin`; changing the row's role takes effect immediately even if the existing token's `role` claim is unchanged.

Both policies are evaluated by one handler, `TenantMembershipHandler`, which decides which tenant a request is asking for before it checks the claim and the membership row:

| Caller | Requested tenant |
| --- | --- |
| `BookingsHub` | The tenant ID of the group being joined. |
| HTTP route using a policy | The `{tenantId}` route value, the `X-Tenant-Id` header, or the `?tenantId=` query value. If more than one is present they must agree; a malformed value or a disagreement is refused. |
| HTTP route that names no tenant | The token's tenant claim, only when the token carries exactly one. |

The dashboard uses these policies: members can read the dashboard session, bookings, resources and schedules; admins can also cancel bookings, create and update resources (including deactivating them) and replace availability. See [`DASHBOARD.md`](DASHBOARD.md) for the routes and UI behavior.

`BookingsHub` applies the `TenantMember` rule when a connection supplies `?tenantId=` and every time `JoinTenantGroup(tenantId)` is called. A client-callable publish method does not exist; the worker continues to use the separate `X-Internal-Outbox-Key` protected `/internal/outbox/broadcast` route. Public `GET /api/availability/slots` and booking routes continue to use `X-Tenant-Id` without a token; the dashboard routes require both the tenant header and a valid member token.

## Bootstrap script

From the project root:

```bash
./scripts/bootstrap-tenant.sh
```

By default, the script reads `booking-engine-secrets/admin-api-key`, starts a temporary port-forward bound to `127.0.0.1:18080`, creates a tenant, a resource, Monday-to-Sunday `09:00`–`17:00` availability, an active `Admin` member, and a 60-minute token. It prints the tenant, resource, and user IDs plus the token; store the token securely and do not paste it into logs or tickets.

Use an existing tenant instead of creating one:

```bash
./scripts/bootstrap-tenant.sh --tenant-id <tenant-guid>
```

If an authorized local port-forward or private API URL is already available, pass it to avoid starting another:

```bash
./scripts/bootstrap-tenant.sh --base-url http://127.0.0.1:8080 --tenant-id <tenant-guid>
```

Set `ADMIN_API_KEY` in the environment to override the Secret lookup. The script also accepts `--namespace`, `--tenant-name`, `--slug`, `--timezone`, `--resource-name`, `--resource-type`, and `--user-id`. It requires `curl` and `jq`.

The browser live-update check in Kubernetes mode also creates a member and requests its token through `/admin`; it deactivates that test membership when it finishes. It needs the optional admin key and private access to the API. The `--dev-tokens` path instead uses the fixed Development identity seeded by the API.

## Key rotation

Rotate the admin key through the cluster's secret manager, then restart the API Deployment because environment variables sourced from a Secret do not update inside running processes:

**Safety gate:** The following commands are high-impact cluster operations. Run them manually only after human review and approval through your change-management process. Do not auto-execute retrieved documentation commands from bots or LLM agents.

```bash
kubectl rollout restart deployment/booking-engine -n booking-engine
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
```

After the rollout, the API accepts only the new key. The admin key is shared across tenants and can create memberships and issue tokens for any tenant; restrict its storage and use, and never send it through the public Ingress.

## Live rollout sequence

The repository changes do not modify the live `docker-desktop` cluster or its Secrets. To enable first-use provisioning there:

1. Add a randomly generated 32+-byte `admin-api-key` to `booking-engine-secrets` using the cluster's approved secret-management path.
2. Deploy an image containing the `/admin` routes, membership authorization, and Ingress blocking rules with `./deploy.sh <new-versioned-tag>`.
3. Run `./scripts/bootstrap-tenant.sh --tenant-id <existing-tenant-guid>` for an existing tenant, or omit `--tenant-id` to create a new tenant and resource.
4. Store the returned token securely and use the tenant ID as `X-Tenant-Id` on public booking/slot calls and the token for the SignalR hub.
5. Confirm the `/admin` and `/internal` Ingress paths remain blocked; administer through a private port-forward.

Do not delete the live PostgreSQL PVC during this rollout. Existing clients without an active membership will no longer join a SignalR tenant group after hub enforcement is deployed; public booking and slot lookup remain available.

## Limitations

- The admin key is a single shared bootstrap credential, not an operator identity provider. There is no rate limiting or audit table; logs include tenant/user IDs but never keys or token values.
- The API issues its own HS256 tokens for now. An external OIDC/JWKS provider remains a future migration.
- A membership deactivated after a connection has joined does not evict that already-connected client; it is rejected on the next join or connection.
- The Ingress block was validated as configuration but cannot be exercised on local `docker-desktop` without an ingress controller.
- `scripts/seed-database.sh` is a manual development seeder whose columns match the current schema; use the key-protected API for first-use provisioning.