# Booking page browser checks

These scripts exercise the booking page with headless Chrome. `spot-check.mjs`,
`reflow-check.mjs`, and `date-selection-check.mjs` use a local stub API;
`live-update-check.mjs` connects to a real Aspire or Kubernetes environment and
creates one real booking.

## Requirements

- Node.js 22 or newer (the scripts use the built-in `WebSocket` client).
- Google Chrome. The scripts use `/Applications/Google Chrome.app/Contents/MacOS/Google Chrome`
  by default; set `CHROME_PATH` if Chrome is installed elsewhere.
- For live checks, network access to the target API and `kubectl` access to the cluster
  when testing Kubernetes (the script reads `admin-api-key`, provisions a test member,
  and fetches its token through `/admin`; it does not print the key or token).

The scripts resolve the booking page's `wwwroot` directory relative to their own file,
so the stubbed checks work regardless of the current working directory. An alternate
`wwwroot` can be passed as the first argument to either stubbed check.

## Stubbed checks

From the repository root:

```sh
node --check scripts/booking-page-checks/spot-check.mjs
node --check scripts/booking-page-checks/reflow-check.mjs
node --check scripts/booking-page-checks/date-selection-check.mjs
node scripts/booking-page-checks/spot-check.mjs
node scripts/booking-page-checks/reflow-check.mjs
node scripts/booking-page-checks/date-selection-check.mjs
```

To run from another working directory, pass the script's absolute path, for example:

```sh
cd /tmp
node /path/to/BookingEngine/scripts/booking-page-checks/spot-check.mjs
node /path/to/BookingEngine/scripts/booking-page-checks/reflow-check.mjs
```

`spot-check.mjs` accepts an optional second argument for screenshots; that path is
relative to the current working directory unless it is absolute.

## Aspire live check

Start the Aspire stack first and provide its tenant/resource IDs and a date with
available slots. The Development stack must explicitly allow unsigned dev tokens.
For the local HTTPS endpoint, Node and Chrome need certificate checks disabled:

```sh
NODE_TLS_REJECT_UNAUTHORIZED=0 node scripts/booking-page-checks/live-update-check.mjs \
  --origin-a https://localhost:7046 \
  --origin-b https://localhost:7046 \
  --tenant <tenant-guid> \
  --resource <resource-guid> \
  --date <YYYY-MM-DD> \
  --dev-tokens --ignore-cert
```

## Kubernetes live check

The default origins are `http://127.0.0.1:7087` and `http://127.0.0.1:7088`, and the
default tenant/resource IDs are the restored local-cluster records. Start one port
forward per API pod in separate terminals, replacing the pod names with those returned
by `kubectl get pods -n booking-engine`:

```sh
kubectl port-forward -n booking-engine pod/<api-pod-a> 7087:8080
kubectl port-forward -n booking-engine pod/<api-pod-b> 7088:8080
```

Then run the check with a date that has enough available slots:

```sh
node scripts/booking-page-checks/live-update-check.mjs --date <YYYY-MM-DD>
```

Pass `--origin-a`, `--origin-b`, `--tenant`, and `--resource` to override the defaults.
The cluster check requires `booking-engine-secrets/admin-api-key` and an active tenant
that already has a resource and availability schedule. It creates a new active `Member`
for the run and obtains its short-lived signed token through `/admin`; use a private
port-forward because the public Ingress blocks `/admin`. The check validates issued-token
acceptance, unsigned-token rejection, booking submission, cross-pod live delivery, focus
recovery, and cleanup-buffer availability. `--inspect-only` skips creating the booking
but still provisions the member and token needed to open the live page.

## Remove the test booking

`live-update-check.mjs` submits one booking using the email
`junie-live-update-check@example.org`. The stale-tab overlap attempt is expected to be
rejected and should not create a second booking. After the run, connect to the same
database and identify the created booking ID and start time:

```sql
SELECT payload->>'bookingId' AS booking_id, payload->>'startUtc' AS start_utc
FROM outbox_messages
WHERE payload->>'customerEmail' = 'junie-live-update-check@example.org'
ORDER BY occurred_at_utc DESC
LIMIT 1;
```

Verify the returned start time matches the `slot to book` reported by the script. Then
delete only that booking and its related outbox messages, substituting the verified ID:

```sql
BEGIN;
DELETE FROM outbox_messages WHERE payload->>'bookingId' = '<booking-id>';
DELETE FROM bookings WHERE id = '<booking-id>'::uuid;
COMMIT;
```

This cleanup is optional for the disposable test database but is recommended when
running against a shared development or cluster database.