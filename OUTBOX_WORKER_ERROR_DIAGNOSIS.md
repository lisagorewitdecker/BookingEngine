# Outbox Worker Error Diagnosis Guide

## The Error

```
Error while polling and broadcasting outbox messages.
```

This error appears in the **outer catch block** of `OutboxProcessorWorker.ExecuteAsync()` at line 68 of `OutboxProcessorWorker.cs`. This is a catch-all for exceptions that escape the main polling logic.

---

## Root Causes & Diagnostics

### 1. **Database Connection String Missing or Invalid**

**Where:** `Program.cs` line 29
```csharp
var connectionString = builder.Configuration.GetConnectionString("bookingdb") 
    ?? throw new InvalidOperationException("Connection string 'bookingdb' not found");
```

**Symptoms:**
- Worker exits on startup with `InvalidOperationException`
- Logs: "Connection string 'bookingdb' not found"

**Diagnosis:**
```bash
# Check if Aspire configuration provides 'bookingdb' connection string
# In AppHost, should be registered like:
# builder.AddPostgres("bookingdb")

# Verify AppHost Program.cs line ~30:
grep -n "AddPostgres" src/BookingEngine.AppHost/Program.cs
```

**Fix:**
1. Ensure `AppHost/Program.cs` calls: `builder.AddPostgres("bookingdb")`
2. Verify in Aspire dashboard that PostgreSQL resource is running
3. Check Worker logs for connection string errors on startup

---

### 2. **PostgreSQL Container Not Running**

**Where:** `OutboxProcessorWorker.ExecuteAsync()` → `ProcessBatchAsync()` → `dbContext.OutboxMessages...ToListAsync()`

**Symptoms:**
- "Error while polling and broadcasting outbox messages" after worker starts
- PostgreSQL container is stopped or unreachable

**Diagnosis:**
```bash
# Check if Postgres is running in Docker
docker ps | grep postgres

# Check Aspire dashboard for PostgreSQL resource status
# Should show "Running" with green indicator

# Manually test connection:
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb -c "SELECT 1"
```

**Fix:**
1. Ensure Postgres container is running: `docker ps | grep postgres`
2. If stopped, restart Aspire AppHost
3. Wait for database to be ready (~5-10 seconds)

---

### 3. **DbContext Initialization Failure**

**Where:** `Program.cs` lines 44-67 (DbContext registration)

**Symptoms:**
- Worker throws exception when creating `AppDbContext`
- Error mentioning migrations or schema mismatch

**Diagnosis:**
```bash
# Check if database schema exists
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
SELECT table_name FROM information_schema.tables 
WHERE table_schema = 'public' 
ORDER BY table_name;
SQL

# Check for migration errors
grep -i "migration\|schema\|table" <worker-logs>
```

**Fix:**
1. Ensure API has run and applied migrations first
2. API automatically applies migrations on startup (see `Program.cs` line ~170)
3. If migrations failed, check API startup logs in Aspire dashboard
4. Manual migration:
   ```bash
   cd src/BookingEngine.Api
   dotnet ef database update
   ```

---

### 4. **HttpClient Configuration Issue**

**Where:** `Program.cs` lines 50-53 (HttpClient registration)

```csharp
builder.Services.AddHttpClient<IOutboxBroadcaster, ApiOutboxBroadcaster>(client =>
{
    client.BaseAddress = new Uri("https+http://api");
});
```

**Symptoms:**
- Worker successfully queries database but fails when calling broadcast endpoint
- HttpRequestException when constructing `HttpClient`

**Diagnosis:**
```bash
# Check if API is reachable from Worker
# In Worker logs, look for: "Connection error while broadcasting message"

# Manual test from worker container/process:
curl -v -X POST https://localhost:7046/internal/outbox/broadcast \
  -H "Content-Type: application/json" \
  -d '{"outboxMessageId":"...","eventType":"...","occurredAtUtc":"...","tenantId":"...","payload":{}}'
```

**Fix:**
1. Verify API is running and accepting requests
2. Check API logs for 5xx errors
3. Verify HTTPS configuration on API
4. Test API health endpoint: `curl -k https://localhost:7046/health`

---

### 5. **DependencyInjection Container Issue**

**Where:** `Program.cs` service registration (lines 20-53)

**Symptoms:**
- `InvalidOperationException` about missing required service
- ServiceProvider construction fails

**Diagnosis:**
```bash
# Check for DI errors in logs:
# "No suitable constructor found for type..."
# "Unable to resolve service..."

# Verify all required services are registered:
grep -n "AddScoped\|AddSingleton\|AddTransient" src/BookingEngine.Worker/Program.cs
```

**Fix:**
1. Ensure `ITenantContext` is registered as `BackgroundOutboxTenantContext`
2. Ensure `IOutboxBroadcaster` is registered
3. Ensure `OutboxProcessorWorker` is registered as `AddHostedService`

---

### 6. **Task.Delay Cancellation Issue**

**Where:** `ExecuteAsync()` line 65 (backoff delay)

```csharp
await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
```

**Symptoms:**
- `OperationCanceledException` not being caught properly
- Worker stops unexpectedly

**Diagnosis:**
```bash
# Check if cancellation is being triggered prematurely:
grep -n "CancellationToken\|IsCancellationRequested" src/BookingEngine.Worker/OutboxProcessorWorker.cs
```

**Fix:**
1. The code **already handles** `OperationCanceledException` correctly (line 60)
2. If still failing, check that `stoppingToken` is passed to all async calls

---

### 7. **Logging Configuration Issue**

**Where:** `Program.cs` lines 54-56

```csharp
builder.Logging
    .SetMinimumLevel(LogLevel.Debug)
    .AddConsole();
```

**Symptoms:**
- Logger is null or not configured
- Exception thrown by logger during initialization

**Fix:**
1. Ensure logging is configured before accessing `_logger`
2. Verify `ILogger<OutboxProcessorWorker>` is injected correctly

---

## Diagnostic Checklist

### Pre-Flight (Before Starting Worker)

- [ ] PostgreSQL running in Docker
  ```bash
  docker ps | grep postgres
  ```

- [ ] API running and healthy
  ```bash
  curl -k https://localhost:7046/health
  ```

- [ ] API has applied migrations
  ```bash
  PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
  SELECT table_name FROM information_schema.tables 
  WHERE table_schema = 'public';
  SQL
  ```

- [ ] Aspire AppHost is running
  - Dashboard: https://localhost:17173
  - All 3 resources should show "Running" (postgres, api, worker)

### Runtime Diagnostics

**Step 1: Check Worker Startup**
```bash
# In Aspire Dashboard: Logs → BookingEngine.Worker
# Look for:
# ✅ "OutboxProcessorWorker starting..."
# ❌ Any exceptions before that message
```

**Step 2: Verify Database Connection**
```bash
# If Worker started, check if it's querying database:
# Look for logs: "Marking X messages as processed"
# Or: "No unprocessed messages found"

# Query database directly:
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
SELECT COUNT(*) FROM outbox_messages WHERE processed_at_utc IS NULL;
SQL
```

**Step 3: Check HTTP Broadcasting**
```bash
# Insert a test outbox message:
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
INSERT INTO outbox_messages (id, tenant_id, event_type, payload, occurred_at_utc)
VALUES (
  gen_random_uuid(),
  '550e8400-e29b-41d4-a716-446655440000'::uuid,
  'TestEvent',
  '{"tenantId": "550e8400-e29b-41d4-a716-446655440000"}',
  NOW()
);
SQL

# Wait 2-3 seconds for Worker to process
# Check logs for: "Broadcasting TestEvent message"
# Check if message was marked processed:
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
SELECT processed_at_utc, attempt_count, last_error 
FROM outbox_messages 
ORDER BY occurred_at_utc DESC LIMIT 1;
SQL
```

---

## Common Error Messages & Solutions

### "Connection string 'bookingdb' not found"
- **Cause:** Aspire configuration missing
- **Solution:** Ensure `AppHost/Program.cs` has `builder.AddPostgres("bookingdb")`

### "Npgsql.NpgsqlException: could not translate host name"
- **Cause:** PostgreSQL not running or unreachable
- **Solution:** Check `docker ps | grep postgres`, restart Aspire

### "An unhandled exception occurred while iterating the results of a query"
- **Cause:** Database schema mismatch (usually migration issue)
- **Solution:** Check API logs for migration errors, manually run `dotnet ef database update`

### "HttpRequestException: The SSL connection could not be established"
- **Cause:** API HTTPS not configured properly
- **Solution:** Check API logs, verify certificate, test with `curl -k`

### "InvalidOperationException: Unable to resolve service for type 'IOutboxBroadcaster'"
- **Cause:** DI container not configured
- **Solution:** Verify `AddHttpClient<IOutboxBroadcaster, ApiOutboxBroadcaster>` in `Program.cs`

### "NullReferenceException in OutboxPayloadExtractor"
- **Cause:** Payload JSON is malformed or missing
- **Solution:** Already handled - message will be dead-lettered. Check `last_error` column in `outbox_messages`

---

## Log Inspection Guide

### Where to Find Logs

**Aspire Dashboard:**
1. Navigate to https://localhost:17173
2. Click "Logs" tab
3. Select "BookingEngine.Worker" from resource dropdown
4. Search for specific error messages

**Console Output:**
```bash
# If running Worker directly (not via Aspire):
dotnet run --project src/BookingEngine.Worker
```

**Docker Logs:**
```bash
# Check PostgreSQL container logs:
docker logs <postgres-container-id>
```

### Key Log Messages to Look For

**Success Indicators:**
```
✅ OutboxProcessorWorker starting...
✅ Marking 1 messages as processed.
✅ Broadcasting BookingUpdated message <id> to tenant <tenant-id>
```

**Error Indicators:**
```
❌ Error while polling and broadcasting outbox messages.
❌ Connection error while broadcasting message
❌ Malformed JSON payload in outbox message
❌ API returned server error (5xx)
❌ Outbox message reached max attempts and was dead-lettered
```

---

## Testing the Full E2E Flow

### 1. Create Test Data
```bash
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
-- Insert tenant
INSERT INTO tenants (id, name, iana_timezone, created_at_utc)
VALUES ('550e8400-e29b-41d4-a716-446655440000'::uuid, 'Test', 'America/New_York', NOW())
ON CONFLICT DO NOTHING;

-- Insert resource
INSERT INTO resources (id, tenant_id, name, buffer_minutes_before, buffer_minutes_after, created_at_utc)
VALUES ('660e8400-e29b-41d4-a716-446655440001'::uuid, 
        '550e8400-e29b-41d4-a716-446655440000'::uuid, 'Room', 15, 15, NOW())
ON CONFLICT DO NOTHING;
SQL
```

### 2. Create Booking (Generates Outbox Message)
```bash
curl -i -X POST https://localhost:7046/api/bookings \
  -k \
  -H "X-Tenant-Id: 550e8400-e29b-41d4-a716-446655440000" \
  -H "Idempotency-Key: test-$(date +%s)" \
  -H "Content-Type: application/json" \
  -d '{
    "resourceId": "660e8400-e29b-41d4-a716-446655440001",
    "customerEmail": "test@example.com",
    "startUtc": "2026-12-01T15:00:00Z",
    "endUtc": "2026-12-01T16:00:00Z"
  }'
```

### 3. Monitor Processing
```bash
# Watch outbox_messages table (run every 2 seconds):
watch -n 2 'PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb -c "
SELECT id, event_type, attempt_count, processed_at_utc, last_error 
FROM outbox_messages 
ORDER BY occurred_at_utc DESC LIMIT 1;"'
```

### 4. Expected Sequence
```
Time  t+0s:  processed_at_utc IS NULL (just created)
Time  t+2s:  Worker polls, finds message
Time  t+3s:  POST /internal/outbox/broadcast → 202 Accepted
Time  t+3s:  processed_at_utc = NOW(), attempt_count = 1
```

---

## If Still Failing

### Enable Debug Logging
1. Modify `Program.cs`:
   ```csharp
   builder.Logging.SetMinimumLevel(LogLevel.Debug);
   ```

2. Restart Worker and capture full logs

### Manual HTTP Test
```bash
# Test broadcast endpoint directly:
curl -v -X POST https://localhost:7046/internal/outbox/broadcast \
  -k \
  -H "Content-Type: application/json" \
  -d '{
    "outboxMessageId": "00000000-0000-0000-0000-000000000000",
    "eventType": "BookingUpdated",
    "occurredAtUtc": "2024-01-01T00:00:00Z",
    "tenantId": "550e8400-e29b-41d4-a716-446655440000",
    "payload": {
      "tenantId": "550e8400-e29b-41d4-a716-446655440000"
    }
  }'
```

### Check Database Connections
```bash
# See active connections:
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres << 'SQL'
SELECT datname, usename, state, query 
FROM pg_stat_activity 
WHERE datname = 'bookingdb';
SQL
```

---

## Summary

The "Error while polling and broadcasting outbox messages" is a catch-all error that means something in the polling loop failed. Use this guide to:

1. **Check prerequisites** - Database, API, schema
2. **Monitor logs** - Aspire dashboard or console
3. **Test components** - Database queries, HTTP calls
4. **Diagnose systematically** - Start with database, then HTTP, then logging

The error is logged at ERROR level with the underlying exception, which will give you the specific root cause.
