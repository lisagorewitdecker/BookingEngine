# Troubleshooting Guide: Outbox → Worker → SignalR Flow

**Last Updated:** November 24, 2026

---

## Overview

This guide helps diagnose issues in the event propagation pipeline:
```
Booking Created → Outbox Message → Worker Polls → Broadcasts to SignalR → Client Receives
```

---

## Quick Diagnostic Commands

```bash
# 1. Verify all processes are running
pgrep -f "BookingEngine\|postgres" | wc -l
# Expected: 3+ (API, Worker, Postgres)

# 2. Check if API is responding
curl -s -k -i https://localhost:7046/ | head -1

# 3. Find PostgreSQL Docker port
docker ps | grep postgres | awk '{print $(NF-1)}'

# 4. Connect to database (replace PORT with result above)
PGPASSWORD="" psql -h 127.0.0.1 -p PORT -U postgres -d bookingdb

# 5. Check API logs
# Open: https://localhost:17173
# Navigate to: Logs → api resource

# 6. Check Worker logs
# Open: https://localhost:17173
# Navigate to: Logs → worker resource
```

---

## Issue: Booking Returns 404 "Tenant Not Found"

### Symptoms
```
HTTP 404
{
  "title": "Tenant Not Found",
  "detail": "No tenant exists with ID '550e8400-e29b-41d4-a716-446655440000'."
}
```

### Root Causes & Solutions

#### Cause 1: Tenant doesn't exist in database

**Verify:**
```sql
SELECT id, name, iana_timezone FROM tenants;
```

**Solution:**
```sql
INSERT INTO tenants (id, name, iana_timezone, created_at_utc)
VALUES (
    '550e8400-e29b-41d4-a716-446655440000'::uuid,
    'Test Tenant',
    'America/New_York',
    NOW()
);
```

#### Cause 2: X-Tenant-Id header not sent

**Verify in curl command:**
```bash
curl -i -X POST "https://localhost:7046/api/bookings" \
  -H "X-Tenant-Id: 550e8400-e29b-41d4-a716-446655440000" \
  ...
```

**Check:** `-H "X-Tenant-Id: ..."` must be present

#### Cause 3: Invalid Tenant ID format

**Verify:**
```bash
# Should be valid UUID (8-4-4-4-12 hex format)
# 550e8400-e29b-41d4-a716-446655440000  ✅ Correct
# 550e8400e29b41d4a716446655440000      ❌ Missing hyphens
# 550e8400-e29b-41d4-a716-44665544000   ❌ Wrong length
```

#### Cause 4: Tenant exists but timezone is NULL

**Verify:**
```sql
SELECT id, iana_timezone FROM tenants 
WHERE id = '550e8400-e29b-41d4-a716-446655440000'::uuid;
```

**Solution:**
```sql
UPDATE tenants 
SET iana_timezone = 'America/New_York' 
WHERE id = '550e8400-e29b-41d4-a716-446655440000'::uuid;
```

---

## Issue: Booking Returns 404 "Resource Not Found"

### Symptoms
```
HTTP 404
{
  "title": "Resource Not Found",
  "detail": "Resource '660e8400-e29b-41d4-a716-446655440001' was not found."
}
```

### Root Causes & Solutions

#### Cause 1: Resource doesn't exist

**Verify:**
```sql
SELECT id, tenant_id, name FROM resources;
```

**Solution:**
```sql
INSERT INTO resources (id, tenant_id, name, buffer_minutes_before, buffer_minutes_after, created_at_utc)
VALUES (
    '660e8400-e29b-41d4-a716-446655440001'::uuid,
    '550e8400-e29b-41d4-a716-446655440000'::uuid,
    'Conference Room',
    15,
    15,
    NOW()
);
```

#### Cause 2: Resource exists but belongs to different tenant

**Verify:**
```sql
SELECT id, tenant_id FROM resources 
WHERE id = '660e8400-e29b-41d4-a716-446655440001'::uuid;
```

**Solution:** Use correct tenant ID, or create resource with correct tenant_id

#### Cause 3: Resource has no availability schedule

**Verify:**
```sql
SELECT COUNT(*) FROM availability_schedules 
WHERE resource_id = '660e8400-e29b-41d4-a716-446655440001'::uuid;
```

**Solution:**
```sql
-- Create Mon-Fri 9am-5pm schedule
INSERT INTO availability_schedules (id, resource_id, day_of_week, start_local_time, end_local_time, created_at_utc)
VALUES
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 1, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 2, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 3, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 4, '09:00:00'::time, '17:00:00'::time, NOW()),
    (gen_random_uuid(), '660e8400-e29b-41d4-a716-446655440001'::uuid, 5, '09:00:00'::time, '17:00:00'::time, NOW());
```

---

## Issue: Booking Returns 422 "Unprocessable Entity" / Outside Operating Hours

### Symptoms
```
HTTP 422
{
  "title": "Unprocessable Entity",
  "detail": "The requested window falls outside the resource's ... availability schedule"
}
```

### Root Causes & Solutions

#### Cause 1: Booking time is outside business hours

**Verify:**
```sql
-- Check resource availability
SELECT day_of_week, start_local_time, end_local_time 
FROM availability_schedules 
WHERE resource_id = '660e8400-e29b-41d4-a716-446655440001'::uuid
ORDER BY day_of_week;

-- Check tenant timezone
SELECT iana_timezone FROM tenants 
WHERE id = '550e8400-e29b-41d4-a716-446655440000'::uuid;
```

**Solution:** Use booking times within schedule
- If schedule is 09:00-17:00 Eastern Time
- Request time should be within that window in that timezone
- Remember to account for buffers (15 mins before/after)

#### Cause 2: Booking spans midnight in local time

**Example that fails:**
```json
{
  "startUtc": "2026-12-01T03:30:00Z",  // 10:30pm previous day Eastern
  "endUtc": "2026-12-01T05:00:00Z"     // 12:00am next day Eastern
}
```

**Solution:** Keep booking within single calendar day in local timezone

#### Cause 3: Booking includes resource buffers that span outside hours

**Verify buffer:**
```sql
SELECT buffer_minutes_before, buffer_minutes_after 
FROM resources 
WHERE id = '660e8400-e29b-41d4-a716-446655440001'::uuid;
```

**Example:**
- Resource: 15 min before, 15 min after buffer
- Schedule: 9:00am - 5:00pm
- Actual bookable: 9:15am - 4:45pm
- Request 9:00am - 10:00am fails (buffer before extends to 8:45am)

---

## Issue: Outbox Message Never Appears in Database

### Symptoms
```
Booking created (HTTP 201) but no row in outbox_messages table
```

### Root Causes & Solutions

#### Cause 1: SaveChangesAsync failed silently

**Check API logs:**
```
1. Open Aspire Dashboard: https://localhost:17173
2. Click "Logs" in sidebar
3. Select "api" resource
4. Search for: "SaveChanges" or booking ID
```

**Look for:**
- Database connection failures
- Constraint violations
- Serialization errors

#### Cause 2: Global query filter preventing visibility

**Verify:**
```sql
-- Query with explicit tenant filter
SELECT COUNT(*) FROM outbox_messages 
WHERE tenant_id = '550e8400-e29b-41d4-a716-446655440000'::uuid;
```

**Note:** Global query filter automatically applies to all queries in API

#### Cause 3: Message created but in different tenant partition

**Verify by listing all:**
```sql
SELECT tenant_id, COUNT(*) FROM outbox_messages 
GROUP BY tenant_id;
```

**Solution:** Use correct tenant ID in X-Tenant-Id header

#### Cause 4: Table migrations not applied

**Verify:**
```sql
SELECT table_name FROM information_schema.tables 
WHERE table_schema = 'public' AND table_name = 'outbox_messages';
```

**Solution:** Run EF Core migrations
```bash
cd src/BookingEngine.Api
dotnet ef database update
```

---

## Issue: Outbox Message Exists But `processed_at_utc` Stays NULL

### Symptoms
```
30+ seconds passed, but outbox_messages shows:
- processed_at_utc: NULL
- attempt_count: 0
- dead_lettered_at_utc: NULL
```

### Root Causes & Solutions

#### Cause 1: Worker process not running

**Verify:**
```bash
pgrep -f "BookingEngine.Worker.*bin"
```

**Solution:** 
```bash
# Check if stopped
pgrep -af "BookingEngine.Worker" 

# If not found, restart via Aspire
# Open Aspire Dashboard and restart worker resource
```

#### Cause 2: Worker polling interval too long

**Verify:** Worker config (default is 30 seconds)
```bash
# Check worker appsettings.json
# or environment variables: OUTBOXWORKER__POLLINTERVAL
```

**Solution:** Reduce polling interval if needed
```bash
# Set to 10 seconds for testing
export OUTBOXWORKER__POLLINTERVAL=10
```

#### Cause 3: Outbox payload cannot be parsed

**Verify:**
```sql
SELECT payload FROM outbox_messages 
WHERE id = '[message_id]'::uuid;
```

**Check:**
- Payload is valid JSON
- Contains required fields (booking details, tenantId)
- No encoding issues

**Solution:** Check worker logs for JSON parsing errors

#### Cause 4: Worker cannot connect to API broadcast endpoint

**Verify:**
1. Check Worker logs for HTTP errors
2. Verify API is running: `curl -s -k https://localhost:7046/`
3. Check if /api/outbox/broadcast endpoint exists

**Solution:**
```bash
# Check API startup logs for endpoint registration
# Should see: "Outbox broadcast endpoint mapped"
```

#### Cause 5: Database connection pooling issue

**Verify:** Worker can connect to database
```bash
# Check worker logs for database errors
docker ps | grep postgres  # Verify container running
```

**Solution:**
- Restart worker
- Check database credentials
- Verify connection string in worker config

---

## Issue: Outbox Broadcast Call Fails (last_error not NULL)

### Symptoms
```
outbox_messages shows:
- processed_at_utc: [timestamp]
- attempt_count: 1-3
- last_error: "Exception: ..." 
```

### Root Causes & Solutions

#### Cause 1: Hub context lookup fails

**Error Example:**
```
"The 'BookingsHub' hub is not registered"
```

**Solution:** Verify hub is registered in API Program.cs
```bash
grep -n "MapHub.*BookingsHub" src/BookingEngine.Api/Program.cs
```

Expected output:
```
app.MapHub<BookingsHub>("/hubs/bookings");
```

#### Cause 2: Tenant group name mismatch

**Error Example:**
```
"Group 'tenant-550e8400...' not found"
```

**Check:** 
- Outbox payload extraction of tenantId
- Group name construction (should be `tenant-{tenantId}`)

**Solution:** Verify payload contains tenantId field

#### Cause 3: SignalR hub broadcast throws exception

**Check API logs:**
```
1. Open Aspire Dashboard
2. Click Logs → api resource
3. Search for "exception" or "broadcast" timestamp
```

**Common issues:**
- Null reference in payload
- JSON serialization failure
- Hub method signature mismatch

#### Cause 4: Worker calling wrong broadcast endpoint

**Verify worker config:**
```bash
# Check OutboxWorker__ApiBaseUrl setting
echo $OUTBOXWORKER__APIBASEURL
# Should be: https://localhost:7046 (or similar)
```

**Solution:** Set correct API URL
```bash
export OUTBOXWORKER__APIBASEURL=https://localhost:7046
```

---

## Issue: SignalR Client Doesn't Receive Event

### Symptoms
```
Outbox processed successfully, but SignalR client gets no event
```

### Root Causes & Solutions

#### Cause 1: SignalR client not connected

**Verify in client code:**
```javascript
console.log("Connection state:", connection.state);
// 0 = Disconnected
// 1 = Connected  ← Should be this
// 2 = Reconnecting
// 3 = Disconnected
```

**Solution:**
```javascript
// Make sure connection is started
await connection.start();
```

#### Cause 2: Client didn't join tenant group

**Verify in client code:**
```javascript
// Must call AFTER connecting
await connection.invoke("JoinTenantGroup", "550e8400-e29b-41d4-a716-446655440000");
```

**Solution:**
```javascript
// Proper order:
await connection.start();
await connection.invoke("JoinTenantGroup", tenantId);
```

#### Cause 3: Tenant ID in connection vs group mismatch

**Check:** 
- Connection query param tenantId
- Group join tenantId
- Outbox payload tenantId

**Solution:** Use same ID in all three places

#### Cause 4: Event listener not registered

**Verify in client code:**
```javascript
// Must register BEFORE connection starts
connection.on("BookingUpdated", (payload) => {
    console.log("Received:", payload);
});

// THEN start connection
await connection.start();
```

**Solution:**
```javascript
// Register events first, then connect
connection.on("BookingUpdated", handler);
connection.on("BookingCancelled", handler);
// ... other events

await connection.start();
```

#### Cause 5: Hub method name mismatch

**Verify:** Exact method name used
```
API broadcasts to: "BookingUpdated"
Client listens on: connection.on("BookingUpdated")
```

**Solution:** Match names exactly (case-sensitive)

#### Cause 6: Message sent to wrong group

**Verify API logs:**
```
Search for: "Group(" or "group name"
Check which group name was used
```

**Solution:** Ensure group name construction is correct
```csharp
// In OutboxBroadcastHandler:
var groupName = $"tenant-{tenantId}";
// If tenantId = "550e8400..."
// groupName = "tenant-550e8400..."
```

---

## Issue: Multiple Attempts (attempt_count > 1) with Errors

### Symptoms
```
outbox_messages shows:
- processed_at_utc: NULL
- attempt_count: 2 or 3
- next_attempt_at_utc: [future timestamp]
- last_error: "[error message]"
```

### Root Causes & Solutions

#### Cause 1: Exponential backoff in action (expected)

**Normal behavior:**
```
Attempt 1: Failed, retry at [now + 30s]
Attempt 2: Failed, retry at [now + 60s]
Attempt 3: Failed, retry at [now + 120s]
```

**Solution:** Wait and monitor; it will eventually succeed or dead-letter

#### Cause 2: Transient network error

**Check error message:**
```
"HttpRequestException: Unable to connect"
"TimeoutException: Request timeout"
```

**Solution:**
- Verify API is running
- Check network connectivity
- Restart API if needed

#### Cause 3: Payload is permanently malformed

**Check error message:**
```
"JsonException" or "Serialization error"
```

**Solution:**
- Query outbox_messages payload
- Validate JSON structure
- Manually fix if needed, then retry

#### Cause 4: Dead-letter after max retries

**Check:**
```sql
SELECT dead_lettered_at_utc, last_error 
FROM outbox_messages 
WHERE id = '[message_id]'::uuid;
```

**If dead_lettered_at_utc is set:**
- Message gave up after max attempts
- Check last_error for final failure reason
- May need manual intervention

**Solution:**
```sql
-- Reset for retry (if safe)
UPDATE outbox_messages 
SET processed_at_utc = NULL, 
    attempt_count = 0, 
    dead_lettered_at_utc = NULL,
    last_error = NULL
WHERE id = '[message_id]'::uuid;
```

---

## Issue: Check Logs in Aspire Dashboard

### How to Access Logs

1. **Open Dashboard:** https://localhost:17173
2. **Click "Logs"** in left sidebar
3. **Select Resource:** "api" or "worker"
4. **Search Logs:**
   - Booking ID: `660e8400...`
   - Tenant ID: `550e8400...`
   - Errors: "exception", "error", "failed"
   - Events: "broadcast", "outbox", "hub"

### Key Log Patterns

**Expected API log entries:**
```
[INFO] Mapping endpoints...
[INFO] Outbox broadcast endpoint mapped
[INFO] SignalR hub at /hubs/bookings
[INFO] Booking created: {bookingId}
[INFO] Broadcasting event to group: tenant-{tenantId}
```

**Expected Worker log entries:**
```
[INFO] Polling outbox_messages...
[INFO] Processing outbox message: {messageId}
[INFO] Extracted tenant ID: {tenantId}
[INFO] Broadcasting to hub...
[INFO] Successfully processed: {messageId}
```

---

## Checklist: If Everything Fails

```
[ ] 1. Restart API
      ps aux | grep BookingEngine.Api
      Kill the process, let Aspire restart it

[ ] 2. Restart Worker
      ps aux | grep BookingEngine.Worker
      Kill the process, let Aspire restart it

[ ] 3. Restart Aspire entirely
      Ctrl+C in Aspire terminal
      dotnet run again

[ ] 4. Clear database (last resort)
      DROP DATABASE bookingdb;
      Recreate via EF Core migrations

[ ] 5. Reconnect SignalR client
      Close connection
      Reconnect fresh

[ ] 6. Check process isolation
      Verify database can be accessed from worker
      Verify API can be called from worker machine

[ ] 7. Enable debug logging
      Set log level to Debug in appsettings
      Check verbose logs in Dashboard
```

---

## Support Resources

- **Aspire Dashboard:** https://localhost:17173
- **OpenAPI document (Development only):** https://localhost:7046/openapi/v1.json
- **SignalR Testing:** https://localhost:7046/hubs/bookings
- **Database Query:** `psql -h 127.0.0.1 -p {PORT} -d bookingdb`

---

**End of Troubleshooting Guide**
