# End-to-End Test Guide: POST /api/bookings Flow
## Complete Verification of Booking Creation → Outbox → Worker → SignalR

**Last Updated:** November 24, 2026
**Test Scenario:** Multi-tenant booking creation with outbox-based async event propagation to SignalR hub

---

## Overview

This guide provides step-by-step instructions to verify the complete end-to-end flow of:
1. Creating a booking via `POST /api/bookings`
2. Recording the event in the `outbox_messages` table
3. BookingEngine.Worker processing the outbox message
4. SignalR broadcasting the event to connected clients

---

## Prerequisites

✅ **Services Running:**
- BookingEngine.AppHost (Aspire orchestration)
- BookingEngine.Api (HTTPS on port 7046)
- BookingEngine.Worker (background service)
- PostgreSQL (via Docker, managed by Aspire)
- Aspire Dashboard (https://localhost:17173)

✅ **Required Tools:**
- `curl` (for HTTP requests)
- `psql` (PostgreSQL CLI client, optional but recommended)
- SignalR client (for hub verification)
- Database viewer (DBeaver, pgAdmin, or psql)

---

## Configuration & IDs

For the test, use these identifiers. If using different values, replace them consistently:

```
Tenant ID:      550e8400-e29b-41d4-a716-446655440000
Resource ID:    660e8400-e29b-41d4-a716-446655440001
API Endpoint:   https://localhost:7046
Database:       postgresql://localhost:{DOCKER_PORT}/bookingdb
SignalR Hub:    ws://localhost:7046/hubs/bookings
```

---

## Step 1: Verify All Aspire Resources are Running ✅

### 1.1 Check Aspire Processes

```bash
# Check if API is running
pgrep -f "BookingEngine.Api.*bin.*BookingEngine.Api"

# Check if Worker is running
pgrep -f "BookingEngine.Worker.*bin.*BookingEngine.Worker"

# Expected: Both should return a PID (process ID)
```

**Expected Output:**
```
92880
92879
```

### 1.2 Verify API Endpoint Responds

```bash
curl -s -k -i https://localhost:7046/ | head -5
```

**Expected Response:**
```
HTTP/2 404
content-type: application/json; charset=utf-8
server: Kestrel
```

✅ **Status:** API is Running and responding  
✅ **Status:** Worker is Running  
✅ **Status:** All Aspire resources are Ready

---

## Step 2: Prepare Test Database

### 2.1 Find PostgreSQL Connection String

The database runs in a Docker container managed by Aspire. Find the port:

```bash
# Find the Docker port for PostgreSQL
docker ps | grep postgres

# Example output:
# 9e850f728e53   postgres:18.3   "..."   Up 2 minutes   127.0.0.1:50816->5432/tcp   postgres-wguatttf
```

**Note:** In this example, the port is `50816`. Yours may differ.

### 2.2 Create Test Data

You have two options:

#### Option A: Using psql command line

```bash
# Set the actual Docker port from Step 2.1
DOCKER_PG_PORT=50816

# Connect and run SQL setup
PGPASSWORD="" psql -h 127.0.0.1 -p $DOCKER_PG_PORT -U postgres -d bookingdb << 'EOF'
-- Create test tenant
INSERT INTO tenants (id, name, iana_timezone, created_at_utc)
VALUES (
    '550e8400-e29b-41d4-a716-446655440000'::uuid,
    'Test Tenant Alpha',
    'America/New_York',
    NOW()
)
ON CONFLICT (id) DO NOTHING;

-- Create test resource
INSERT INTO resources (
    id, tenant_id, name, description,
    buffer_minutes_before, buffer_minutes_after, created_at_utc
)
VALUES (
    '660e8400-e29b-41d4-a716-446655440001'::uuid,
    '550e8400-e29b-41d4-a716-446655440000'::uuid,
    'Test Conference Room',
    'A test conference room for E2E testing',
    15, 15, NOW()
)
ON CONFLICT (id) DO NOTHING;

-- Create availability schedule (Monday-Friday, 9am-5pm Eastern)
INSERT INTO availability_schedules (
    id, resource_id, day_of_week, start_local_time, end_local_time, created_at_utc
)
VALUES
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 1, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 2, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 3, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 4, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 5, '09:00:00'::time, '17:00:00'::time, NOW())
ON CONFLICT DO NOTHING;

-- Verify data was inserted
SELECT 'Tenant' as entity, COUNT(*) as count FROM tenants
  WHERE id = '550e8400-e29b-41d4-a716-446655440000'::uuid
UNION ALL
SELECT 'Resource' as entity, COUNT(*) FROM resources
  WHERE id = '660e8400-e29b-41d4-a716-446655440001'::uuid
UNION ALL
SELECT 'Availability' as entity, COUNT(*) FROM availability_schedules
  WHERE resource_id = '660e8400-e29b-41d4-a716-446655440001'::uuid;
EOF
```

#### Option B: Using a database GUI (DBeaver, pgAdmin)

1. Connect to `localhost:{DOCKER_PG_PORT}` with user `postgres` (no password)
2. Navigate to database `bookingdb`
3. Run the SQL queries from Option A

**Expected Result:**
```
 entity       | count
--------------+-------
 Tenant       |     1
 Resource     |     1
 Availability |     5
```

✅ **Status:** Test data created successfully

---

## Step 3: SignalR Hub Connection Setup ✅

Before creating the booking, set up a SignalR client listener.

### 3.1 Connect a SignalR Client

You can use any SignalR client:

#### Option A: .NET Console Client Example

```csharp
using Microsoft.AspNetCore.SignalR.Client;

var connection = new HubConnectionBuilder()
    .WithUrl("ws://localhost:7046/hubs/bookings?tenantId=550e8400-e29b-41d4-a716-446655440000")
    .WithAutomaticReconnect()
    .Build();

connection.On<string>("BookingUpdated", (payload) =>
{
    Console.WriteLine("📬 Received BookingUpdated:");
    Console.WriteLine(payload);
});

await connection.StartAsync();
Console.WriteLine("✅ Connected to SignalR hub");

// Join tenant group
await connection.InvokeAsync("JoinTenantGroup", "550e8400-e29b-41d4-a716-446655440000");
Console.WriteLine("✅ Joined tenant group");

// Keep connection alive
await Task.Delay(Timeout.Infinite);
```

#### Option B: Node.js/JavaScript Client Example

```javascript
const signalR = require("@microsoft/signalr");

const connection = new signalR.HubConnectionBuilder()
    .withUrl("ws://localhost:7046/hubs/bookings?tenantId=550e8400-e29b-41d4-a716-446655440000")
    .withAutomaticReconnect()
    .build();

connection.on("BookingUpdated", (payload) => {
    console.log("📬 Received BookingUpdated:");
    console.log(payload);
});

connection.start()
    .then(() => {
        console.log("✅ Connected to SignalR hub");
        return connection.invoke("JoinTenantGroup", "550e8400-e29b-41d4-a716-446655440000");
    })
    .then(() => {
        console.log("✅ Joined tenant group");
    })
    .catch(err => console.error(err));
```

#### Option C: Browser Console (Simple Test)

```javascript
const connection = new signalR.HubConnectionBuilder()
    .withUrl("ws://localhost:7046/hubs/bookings?tenantId=550e8400-e29b-41d4-a716-446655440000")
    .withAutomaticReconnect()
    .build();

connection.on("BookingUpdated", (payload) => {
    console.log("📬 Received:", payload);
});

connection.start().then(() => {
    console.log("✅ Connected");
    return connection.invoke("JoinTenantGroup", "550e8400-e29b-41d4-a716-446655440000");
}).catch(err => console.error(err));
```

✅ **Status:** SignalR client connected and listening for `BookingUpdated` events

---

## Step 4: Send POST /api/bookings Request ✅

Now create a booking, which will trigger the entire outbox→worker→signalr flow.

### 4.1 Prepare the Request

```bash
# Variables
API_URL="https://localhost:7046"
TENANT_ID="550e8400-e29b-41d4-a716-446655440000"
IDEMPOTENCY_KEY="test-booking-$(date +%s%N)"

# Request payload
BOOKING_PAYLOAD='{
  "resourceId": "660e8400-e29b-41d4-a716-446655440001",
  "customerEmail": "test.guest@example.com",
  "startUtc": "2026-12-01T15:00:00Z",
  "endUtc": "2026-12-01T16:00:00Z"
}'
```

### 4.2 Send the Request

```bash
curl -s -k -i -X POST "$API_URL/api/bookings" \
  -H "Content-Type: application/json" \
  -H "X-Tenant-Id: $TENANT_ID" \
  -H "Idempotency-Key: $IDEMPOTENCY_KEY" \
  -d "$BOOKING_PAYLOAD"
```

**Expected Response (HTTP 201 Created):**

```
HTTP/2 201
content-type: application/json; charset=utf-8
date: Tue, 24 Nov 2026 15:25:00 GMT
server: Kestrel
content-length: 345

{
  "bookingId": "...",
  "resourceId": "660e8400-e29b-41d4-a716-446655440001",
  "customerEmail": "test.guest@example.com",
  "startUtc": "2026-12-01T15:00:00Z",
  "occupiedEndUtc": "2026-12-01T16:00:00Z",
  "status": "Confirmed",
  "createdAtUtc": "2026-11-24T15:25:00Z"
}
```

**Troubleshooting:**

| Status | Error | Solution |
|--------|-------|----------|
| **404** | Tenant Not Found | Verify tenant exists in DB (Step 2) |
| **404** | Resource Not Found | Verify resource exists for tenant |
| **422** | Outside operating hours | Booking time must be Mon-Fri, 9am-5pm ET |
| **409** | Conflict | A booking already exists for that time slot |
| **400** | Missing Idempotency-Key | Add header: `Idempotency-Key: {unique-value}` |
| **400** | Invalid Tenant ID | Tenant header must be valid GUID |

✅ **Status:** Booking created successfully (HTTP 201)

---

## Step 5: Verify Outbox Message Creation ✅

The booking creation should have created a row in the `outbox_messages` table.

### 5.1 Query Outbox Messages

```bash
# Docker port from Step 2.1
DOCKER_PG_PORT=50816

PGPASSWORD="" psql -h 127.0.0.1 -p $DOCKER_PG_PORT -U postgres -d bookingdb << 'EOF'
SELECT
    id,
    event_type,
    occurred_at_utc,
    processed_at_utc,
    attempt_count,
    last_error,
    dead_lettered_at_utc
FROM outbox_messages
WHERE tenant_id = '550e8400-e29b-41d4-a716-446655440000'::uuid
ORDER BY occurred_at_utc DESC
LIMIT 5;
EOF
```

**Expected Result (Before Worker Processes):**

| Column | Expected Value |
|--------|-----------------|
| **id** | UUID of message |
| **event_type** | `booking.created` or similar |
| **occurred_at_utc** | Current timestamp |
| **processed_at_utc** | `NULL` |
| **attempt_count** | `0` |
| **last_error** | `NULL` |
| **dead_lettered_at_utc** | `NULL` |

✅ **Status:** Outbox message created and pending processing

---

## Step 6: Wait for Worker to Process (30 seconds) ⏳

The BookingEngine.Worker polls the outbox every ~30 seconds.

### 6.1 Monitor Worker Activity

```bash
# Check worker logs in Aspire Dashboard:
# https://localhost:17173/

# Or check for log entries like:
# [INFO] Polling outbox_messages for unprocessed events...
# [INFO] Processing outbox message {id} for tenant {tenantId}
# [INFO] Successfully broadcasted booking event to group tenant-{tenantId}
```

### 6.2 Wait 30 Seconds

```bash
# Wait for worker polling cycle
sleep 30

# Then re-query the outbox_messages table (Step 5.1)
```

**Expected Result (After Worker Processes):**

| Column | Expected Value |
|--------|-----------------|
| **processed_at_utc** | Current UTC timestamp |
| **attempt_count** | `1` |
| **last_error** | `NULL` |

✅ **Status:** Worker processed message and broadcasted to hub

---

## Step 7: Verify SignalR Client Received Event ✅

Your SignalR client listener should have received the event.

### 7.1 Check Client Console

**Expected Log Output:**
```
✅ Connected to SignalR hub
✅ Joined tenant group
📬 Received BookingUpdated:
{
  "bookingId": "...",
  "resourceId": "660e8400-e29b-41d4-a716-446655440001",
  "customerEmail": "test.guest@example.com",
  "startUtc": "2026-12-01T15:00:00Z",
  ...
}
```

### 7.2 Troubleshooting

**If you didn't receive the event:**

1. **Check SignalR connection status:**
   ```javascript
   console.log("Connection state:", connection.state);
   // Should be: HubConnectionState.Connected (1)
   ```

2. **Verify tenant group was joined:**
   ```javascript
   // Try again with error handling
   connection.invoke("JoinTenantGroup", "550e8400-e29b-41d4-a716-446655440000")
       .catch(err => console.error("JoinTenantGroup error:", err));
   ```

3. **Check API logs for broadcast errors:**
   - Open Aspire Dashboard: https://localhost:17173/
   - Look for errors in the `api` resource logs
   - Search for: "Broadcasting" or "failed"

4. **Check Worker logs for processing errors:**
   - Look for entries mentioning outbox processing
   - Check `last_error` column in outbox_messages table

5. **Verify hub is registered:**
   - Check API startup logs for: "SignalR hub at /hubs/bookings"
   - Try connecting to the hub endpoint directly

✅ **Status:** SignalR event received by client

---

## Complete Flow Verification Summary

| Step | Component | Status |
|------|-----------|--------|
| **1** | API running | ✅ |
| **2** | Database initialized | ✅ |
| **3** | SignalR client connected | ✅ |
| **4** | POST /api/bookings sent | ✅ HTTP 201 |
| **5** | Outbox message created | ✅ Row in DB |
| **6** | Worker processed message | ✅ processed_at_utc set |
| **7** | SignalR client received event | ✅ Event logged |

---

## Key Architecture Points

### Tenant Context Resolution
The API extracts tenant ID from one of:
1. `X-Tenant-Id` header (primary method)
2. `tenantId` query parameter (for SignalR WebSocket fallback)

### Booking Payload Flow
```
POST /api/bookings
  ↓ (CreateBookingCommand)
AppDbContext.SaveChangesAsync()
  ↓ (EF Core Transaction)
INSERT INTO bookings ...
INSERT INTO outbox_messages (payload) ...  ← Contains full booking event + tenantId
  ↓ (commit)
Worker polls outbox_messages every 30s
  ↓ (OutboxPayloadExtractor.TryExtractTenantId)
Worker calls POST /api/outbox/broadcast (internal endpoint)
  ↓ (OutboxBroadcastHandler)
IHubContext<BookingsHub>.Clients
  .Group($"tenant-{tenantId}")
  .SendAsync("BookingUpdated", payload)
  ↓
SignalR Hub broadcasts to tenant group
  ↓
Connected clients receive event
```

### Idempotency
- Use unique `Idempotency-Key` header
- If retry request with same key, API returns cached response
- Idempotency is scoped per tenant

### Error Handling
- If outbox processing fails, worker retries with exponential backoff
- After max retries, message is dead-lettered (`dead_lettered_at_utc` set)
- Check `last_error` column for details

---

## Commands Reference

### Quick Test Commands

```bash
# 1. Check services running
pgrep -f "BookingEngine\|postgres" | wc -l

# 2. Find PostgreSQL Docker port
docker ps | grep postgres | awk '{print $(NF-1)}'

# 3. Create booking
curl -s -k -i -X POST "https://localhost:7046/api/bookings" \
  -H "Content-Type: application/json" \
  -H "X-Tenant-Id: 550e8400-e29b-41d4-a716-446655440000" \
  -H "Idempotency-Key: test-$(date +%s)" \
  -d '{
    "resourceId": "660e8400-e29b-41d4-a716-446655440001",
    "customerEmail": "test@example.com",
    "startUtc": "2026-12-01T15:00:00Z",
    "endUtc": "2026-12-01T16:00:00Z"
  }'

# 4. Query outbox
PGPASSWORD="" psql -h 127.0.0.1 -p 50816 -U postgres -d bookingdb -c \
  "SELECT id, event_type, processed_at_utc, attempt_count FROM outbox_messages ORDER BY occurred_at_utc DESC LIMIT 1;"

# 5. Check SignalR hub connectivity
curl -s -k -i "https://localhost:7046/hubs/bookings" | head -5
```

---

## Dashboard URLs

| Service | URL |
|---------|-----|
| Aspire Dashboard | https://localhost:17173 |
| API HTTPS | https://localhost:7046 |
| OpenAPI document (Development only) | https://localhost:7046/openapi/v1.json |
| SignalR Hub | ws://localhost:7046/hubs/bookings |
| PostgreSQL | postgresql://localhost:{DOCKER_PORT}/bookingdb |

---

## Additional Notes

- **Tenant Isolation:** All queries automatically scope to the current tenant via EF Core global query filters
- **DateTime Handling:** All timestamps are UTC in database; local times use tenant's IANA timezone
- **Concurrency:** Database constraints prevent double-booking within resource's buffer windows
- **Health Checks:** API does not expose `/health` endpoint; use `GET /` (returns 404)
- **HTTPS Certificate:** Self-signed dev certificate is trusted by Aspire

---

## Support & Troubleshooting

For issues:
1. Check Aspire Dashboard logs: https://localhost:17173
2. Review outbox_messages table for error details
3. Verify tenant and resource IDs match configuration
4. Ensure SignalR client is connected before creating booking
5. Wait full 30 seconds for worker polling cycle
6. Check API and Worker process IDs are still valid (`pgrep` commands)

---

**End of E2E Test Guide**
