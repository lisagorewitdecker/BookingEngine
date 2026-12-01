# Outbox Worker Error - Quick Troubleshooting

## The Error
```
Error while polling and broadcasting outbox messages.
```

## ⚡ 60-Second Diagnosis

### Is This Error Showing in Aspire Logs?
1. **Stop here if:** No error (worker is working fine) ✅
2. **Continue if:** Yes, seeing "Error while polling..." ❌

### Check 3 Things

#### 1. Is PostgreSQL Running?
```bash
docker ps | grep postgres
```
✅ **Yes?** Go to Step 2  
❌ **No?** Restart Aspire AppHost and wait 10 seconds

#### 2. Is API Healthy?
```bash
curl -k https://localhost:7046/health
```
✅ **Returns "Healthy"?** Go to Step 3  
❌ **Connection refused or error?** Restart API in Aspire dashboard

#### 3. Any Specific Error in Worker Log?
1. Go to Aspire Dashboard (https://localhost:17173)
2. Click **Logs** tab
3. Select **BookingEngine.Worker**
4. **Copy the full error message** (not just the first line)

---

## 🔍 Identify Your Error & Fix It

### Error: "Connection string 'bookingdb' not found"
**Fix:** This is a startup error, not polling error. Check AppHost configuration.
```bash
grep "AddPostgres" src/BookingEngine.AppHost/Program.cs
```

---

### Error: "could not translate host name"
**Fix:** PostgreSQL container crashed. Restart Aspire:
```bash
# Kill AppHost
# Restart it
# Wait 10 seconds for containers to start
```

---

### Error: "Authentication failed for user 'postgres'"
**Fix:** PostgreSQL credentials mismatch. Check:
```bash
# Default Aspire credentials are: postgres / (empty password)
# If error persists, restart PostgreSQL container
docker restart <postgres-container-id>
```

---

### Error: "table outbox_messages does not exist"
**Fix:** Database schema not initialized. The API should auto-migrate:
1. Check API startup logs (Aspire → Logs → BookingEngine.Api)
2. Look for "Applying EF Core migrations"
3. If not there, manually run:
   ```bash
   cd src/BookingEngine.Api
   dotnet ef database update
   ```

---

### Error: "The SSL connection could not be established"
**Fix:** API HTTPS configuration issue. Worker can't reach API endpoint.
1. Check API is running: `curl -k https://localhost:7046/health`
2. Check Worker HttpClient base URL: Should be `https+http://api`
3. If still failing, check API logs for startup HTTPS errors

---

### Error: "Unable to resolve service for type 'IOutboxBroadcaster'"
**Fix:** Dependency injection not configured. Check Program.cs:
```bash
grep -A 3 "AddHttpClient.*IOutboxBroadcaster" src/BookingEngine.Worker/Program.cs
```
Should output:
```csharp
builder.Services.AddHttpClient<IOutboxBroadcaster, ApiOutboxBroadcaster>(client =>
{
    client.BaseAddress = new Uri("https+http://api");
});
```

---

### Error: "Exception: Npgsql.PostgresException..."
**Fix:** Database query failed. Check:
1. Is the outbox_messages table schema correct?
   ```bash
   PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
   \d outbox_messages
   SQL
   ```
2. Are all expected columns present?
   - id, tenant_id, event_type, payload, occurred_at_utc, processed_at_utc, attempt_count, ...

---

### Error: "HttpRequestException: 404 Not Found"
**Fix:** Broadcast endpoint not found. The endpoint path is wrong or not mapped.
1. Check API Program.cs for: `app.MapOutboxBroadcastEndpoints();`
2. Should map to: `/internal/outbox/broadcast` (NOT under `/api` group)
3. If missing, add this to Program.cs after line ~217:
   ```csharp
   app.MapOutboxBroadcastEndpoints();
   ```

---

### Error: "HttpRequestException: 500 Internal Server Error"
**Fix:** Broadcast endpoint threw exception. Check API logs:
1. Aspire Dashboard → Logs → BookingEngine.Api
2. Filter for the timestamp when Worker error occurred
3. Look for: "Failed to broadcast outbox message"
4. Common causes:
   - TenantId parsing failed (not a valid GUID)
   - SignalR Hub is not initialized
   - Database update failed

---

### Error: "OperationCanceledException"
**Fix:** Graceful shutdown. This is expected when stopping Worker. Not an error.
- Check if Worker was deliberately stopped
- If not, check if another process is terminating the Worker

---

### Error: Generic/Unknown
**Fix:** Enable debug logging:
1. Edit `src/BookingEngine.Worker/Program.cs` line 51:
   ```csharp
   builder.Logging.SetMinimumLevel(LogLevel.Debug);  // Changed from Warning
   ```
2. Rebuild and restart Worker
3. Full exception details will appear in logs

---

## 🧪 Verify It's Fixed

### Quick Test
```bash
# 1. Create a test outbox message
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

# 2. Watch logs (in Aspire)
# Should see: "Broadcasting TestEvent message" within 2-3 seconds

# 3. Verify message was processed
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb << 'SQL'
SELECT processed_at_utc, attempt_count, last_error 
FROM outbox_messages 
ORDER BY occurred_at_utc DESC LIMIT 1;
SQL

# Expected result:
# processed_at_utc = current timestamp (not NULL)
# attempt_count = 1
# last_error = NULL
```

✅ **If all three are true:** Worker is working!  
❌ **If processed_at_utc is still NULL:** Error not fixed yet

---

## 📞 Still Need Help?

### Gather Diagnostic Info
```bash
# 1. Full Worker log (last 100 lines)
# From Aspire Logs → BookingEngine.Worker → Copy all

# 2. API health check
curl -k https://localhost:7046/health

# 3. Database connectivity
PGPASSWORD="" psql -h 127.0.0.1 -p 5432 -U postgres -d bookingdb -c "SELECT NOW();"

# 4. Check if API broadcast endpoint exists
curl -k https://localhost:7046/internal/outbox/broadcast -X POST \
  -H "Content-Type: application/json" \
  -d '{}' 2>&1 | head -20
```

### Post-Mortem Questions
1. When did the error start? (After deployment? After restart?)
2. Was the system working before?
3. Can you create a booking? (`curl POST /api/bookings`)
4. Does the booking get saved to database?
5. Is the outbox_messages row created?

---

## 📚 Reference Docs

- Full diagnosis guide: `OUTBOX_WORKER_ERROR_DIAGNOSIS.md`
- E2E testing guide: `E2E_BOOKING_TEST_GUIDE.md`
- Troubleshooting: `TROUBLESHOOTING_E2E_FLOW.md`
- Architecture: See `Logs` → View `BookingsHub.cs` comments for data flow
