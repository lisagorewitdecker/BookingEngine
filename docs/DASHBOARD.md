# Tenant dashboard

The static dashboard is served at `/dashboard/` by the API. It uses the locally served Bootstrap and SignalR assets, and does not add a separate frontend service or build stage.

## Local addresses

- Tenant dashboard: <https://localhost:7046/dashboard/>. The Aspire dashboard's `api` resource has a **Tenant dashboard** link.
- Booking page: `https://localhost:7046/booking/?tenantId=<tenant-guid>&resourceId=<resource-guid>`. The page needs both IDs, so the Aspire `api` resource does not link to a bare `/booking/` URL; open an active resource's **Open booking page** link from the tenant dashboard to get a booking URL with its tenant and resource IDs.

See the [README local URLs table](../README.md#local-urls) for the local API health and HTTP addresses, Aspire dashboard port, and a working booking URL for the current database volume.

## Sign in

Paste a short-lived access token issued for an active tenant membership. The page reads the tenant GUID from the token for routing; it does not treat the decoded claim as authorization. The API still verifies the tenant claim against the active membership. A convenient link can carry the token in the URL fragment:

```text
https://localhost:7046/dashboard/#access_token=<url-encoded-jwt>
```

Fragments are not sent in the HTTP request. The page reads the token in the browser, removes the fragment from the address bar and keeps it in `sessionStorage` for that tenant until the tab session ends or the user signs out. After a successful sign-in the page adds `?tenantId=<tenant-guid>` to the address, so a reload in the same tab finds the stored token; that query value holds the tenant GUID only, never the token. Do not share token-bearing links, and use only short-lived tokens. Tokens containing multiple tenant IDs need a `?tenantId=<tenant-guid>` query value to select the intended tenant; for the usual single-tenant token, you do not need to add it yourself. The same setup flow is described in [`FIRST_USE_PROVISIONING.md`](FIRST_USE_PROVISIONING.md).

The dashboard decodes the JWT `exp` claim only to display a countdown; the API remains authoritative for token validity. At five minutes remaining, the page offers **Use a new token** and checks the replacement against `/api/dashboard/session` before storing it and restarting the hub connection. The current filters and active tab stay in place. At expiry or on any 401, the page clears the stored token and returns to the token-only sign-in form; an optional `tenantId` query value remains available when needed to select among multiple tenant claims. A 403 from `/session` signs out; a 403 from another route re-reads the session and updates the role-gated controls if the membership is still active.

Every dashboard HTTP request sends the token as `Authorization: Bearer` and the tenant GUID read from the token as `X-Tenant-Id`. The API authorizes the named tenant against the token claims and the current `tenant_memberships` row. Invalid, expired, inactive or mismatched identities are rejected; changing the membership role takes effect without reissuing a token.

## Routes

All routes below require `TenantMember`; the four write routes marked **Admin** additionally require `TenantAdmin`.

| Method and route | Access | Behavior |
| --- | --- | --- |
| `GET /api/dashboard/session` | Member | Returns tenant name, slug, timezone, caller GUID and current membership role. |
| `GET /api/dashboard/bookings?fromUtc=&toUtc=&status=&resourceId=&limit=&cursor=` | Member | Lists bookings ordered by `(startUtc, bookingId)`. The default limit is 100; allowed limits are 1–200. Use `nextCursor` to fetch the next keyset page; `truncated` is true exactly when another page is available. An unreadable cursor returns 400. Cancelled rows include `cancelledAtUtc` and `cancelledByUserId`. Date bounds filter booking start times; status is `Pending`, `Confirmed`, `Cancelled` or `Completed`. |
| `GET /api/dashboard/resources` | Member | Lists tenant resources, active state and weekly availability windows. |
| `POST /api/dashboard/bookings/{bookingId}/cancel` `{ "reason": "..." }` | **Admin** | Cancels a `Pending` or `Confirmed` booking before its start and returns the cancellation reason, timestamp and actor. Repeating a cancellation returns the original state without another event; `Completed` or already-started bookings return 409. Unknown or other-tenant IDs return 404; invalid reasons return 400. |
| `POST /api/dashboard/resources` | **Admin** | Creates a resource with `name`, `resourceType`, `capacity` and `bufferMinutesAfter`. |
| `PUT /api/dashboard/resources/{resourceId}` | **Admin** | Updates a resource's name, type, capacity, buffer and active state using the creation validation rules. Other-tenant IDs return 404; concurrent updates return 409. Deactivation returns no public availability slots and new bookings fail with 422 `booking.resource_inactive`; existing bookings remain unchanged, and buffer changes affect new bookings only. |
| `PUT /api/dashboard/resources/{resourceId}/availability` `{ "windows": [...] }` | **Admin** | Replaces the complete weekly schedule. Windows use `dayOfWeek`, `startLocalTime` and `endLocalTime`; overlaps and invalid ranges return 400. An empty list clears the schedule. |

Tenant and member provisioning remain on the key-protected `/admin` API; the dashboard does not manage tenants, members or tokens. Public booking and slot-availability routes remain tenant-header scoped and do not require a JWT.

## Page behavior and limitations

- The bookings tab has date, status and resource filters; admins can cancel eligible bookings with a reason.
- The bookings tab loads the first page by default and offers **Load more** for subsequent pages. Changing filters, refreshing, or receiving a live booking update starts again from the first page.
- The resources tab shows weekly availability; Admins can add or edit resources, deactivate them, and replace all seven days of a resource's schedule. Inactive resources display an **Inactive** badge.
- Active resources link to their public booking page. In the same tab, the booking page can reuse the dashboard member token for live updates and provides a return link; invalid booking URLs offer a dashboard recovery link.
- The dashboard connects to `/hubs/bookings` with the same tenant token. `BookingUpdated` triggers a debounced booking-list refresh; the client cannot publish messages to the hub.
- The hub closes a connection when its token expires. HTTP requests re-check active membership, but a member deactivated while already connected can continue receiving hub events until token expiry; short token lifetimes limit this window.
- An open `/booking/` page reloads availability when a matching resource emits `BookingCancelledEvent`, so newly freed times become selectable without a manual refresh.
- Booking cancellation is constrained by `Booking.Cancel`: bookings can be cancelled up to, but not including, their start time. Cancelled bookings retain the reason, cancellation timestamp and acting user ID.
- Requests and returned values are rendered with DOM text nodes, not inserted as HTML. The API remains the authority for tenant isolation and role checks; hiding write controls in the page is only a usability measure.
- The exact-slot index is non-unique so a cancelled booking does not prevent a later booking for the same interval. PostgreSQL's exclusion constraint continues to reject overlapping active bookings.