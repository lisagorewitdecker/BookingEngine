# Outbox Worker Error - Response Summary

## Your Issue
You reported: **"Error while polling and broadcasting outbox messages."**

This is a critical error that appears when the BookingEngine.Worker encounters an unhandled exception in its main polling loop.

---

## What This Error Means

The `OutboxProcessorWorker.ExecuteAsync()` method has a catch-all exception handler that logs this error when something goes wrong in the polling loop. This could be:

1. **Database connection failed** (can't reach PostgreSQL)
2. **Database query failed** (schema mismatch, table missing, permission error)
3. **Worker can't reach API** (network connectivity, HTTPS issue)
4. **Dependency injection failed** (services not registered)
5. **HTTP client initialization failed** (configuration error)

---

## ⚡ 5-Minute Fix

### 1. Check What's Actually Running
```bash
# Terminal 1: Check if PostgreSQL is in Docker
docker ps | grep postgres

# Terminal 2: Check if API is responding
curl -k https://localhost:7046/health

# Terminal 3: Check Aspire Dashboard
# Open browser → https://localhost:17173
# All 3 resources should show "Running" (green)
```

### 2. Find the Root Cause
1. Open Aspire Dashboard (https://localhost:17173)
2. Click **Logs** tab
3. Select **BookingEngine.Worker** from dropdown
4. **Copy the full error message** (expand if needed)
5. It will look like:
   ```
   Error while polling and broadcasting outbox messages.
   [Exception details here]
   ```

### 3. Match & Fix
Use the error message you copied to find the fix below:

| Error Message | Root Cause | Fix |
|---|---|---|
| "Connection string 'bookingdb' not found" | Aspire config missing | Check `AppHost/Program.cs` has `builder.AddPostgres("bookingdb")` |
| "could not translate host name" | PostgreSQL not running | Restart Aspire: `dotnet run --project src/BookingEngine.AppHost` |
| "Authentication failed for user 'postgres'" | PostgreSQL credentials wrong | Restart PostgreSQL container |
| "table outbox_messages does not exist" | Migrations not applied | Run `dotnet ef database update` in `src/BookingEngine.Api` |
| "The SSL connection could not be established" | API not reachable | Check `curl -k https://localhost:7046/health` |
| "HttpRequestException: 404 Not Found" | Broadcast endpoint missing | Check `API/Program.cs` line ~217 has `app.MapOutboxBroadcastEndpoints();` |
| "HttpRequestException: 500" | API threw exception | Check API logs in Aspire for broadcast handler errors |
| "Unable to resolve service for type 'IOutboxBroadcaster'" | DI not configured | Verify `Worker/Program.cs` line 50-53 has HttpClient registration |

---

## 📚 Documentation Provided

I've created **three comprehensive guides** in your repository:

### 1. **OUTBOX_WORKER_ERROR_QUICK_FIX.md**
   - 60-second diagnosis
   - Common errors with one-line fixes
   - Quick test to verify fix worked
   - **Start here if you're in a hurry**

### 2. **OUTBOX_WORKER_ERROR_DIAGNOSIS.md**
   - Full diagnostic guide (7 root causes)
   - Pre-flight checklist
   - Runtime diagnostics (5 steps)
   - Log inspection guide
   - **Use this for thorough troubleshooting**

### 3. **WORKER_ERROR_RESPONSE_SUMMARY.md** (this file)
   - Quick overview
   - Error matching table
   - Verification procedures
   - **This is your starting point**

---

## 🧪 Verify It's Fixed

After applying the fix, run this test:

```bash
#!/bin/bash
# 1. Find PostgreSQL port
PORT=$(docker ps | grep postgres | grep -oE '5432|[0-9]{5}' | head -1)

# 2. Create a test outbox message
PGPASSWORD="" psql -h 127.0.0.1 -p $PORT -U postgres -d bookingdb << 'SQL'
INSERT INTO outbox_messages 
  (id, tenant_id, event_type, payload, occurred_at_utc)
VALUES (
  gen_random_uuid(),
  '550e8400-e29b-41d4-a716-446655440000'::uuid,
  'TestEvent',
  '{"tenantId": "550e8400-e29b-41d4-a716-446655440000"}',
  NOW()
);
SQL

# 3. Wait 5 seconds for Worker to process
sleep 5

# 4. Check if message was processed
PGPASSWORD="" psql -h 127.0.0.1 -p $PORT -U postgres -d bookingdb << 'SQL'
SELECT processed_at_utc, attempt_count, last_error 
FROM outbox_messages 
ORDER BY occurred_at_utc DESC 
LIMIT 1;
SQL
```

**Expected Result:**
```
processed_at_utc | attempt_count | last_error
─────────────────┼───────────────┼───────────
(current time)   | 1             | (null)
```

✅ **If this is what you see:** Worker is working!  
❌ **If processed_at_utc is still NULL after 10 seconds:** Fix didn't work, go to next step

---

## 🔍 If Still Failing

### Enable Debug Logging
1. Edit `src/BookingEngine.Worker/Program.cs` line 51:
   ```csharp
   builder.Logging.SetMinimumLevel(LogLevel.Debug);  // Changed from Warning
   ```

2. Rebuild and restart Worker

3. Full exception details will appear in logs

### Gather Diagnostic Info
When asking for help, provide:

```bash
# 1. Worker startup log (last 50 lines)
# From Aspire Logs → BookingEngine.Worker → Copy last 50 lines

# 2. API health
curl -k https://localhost:7046/health

# 3. Database connectivity
PORT=$(docker ps | grep postgres | grep -oE '5432|[0-9]{5}' | head -1)
PGPASSWORD="" psql -h 127.0.0.1 -p $PORT -U postgres -d bookingdb -c "SELECT NOW();"

# 4. Outbox schema
PGPASSWORD="" psql -h 127.0.0.1 -p $PORT -U postgres -d bookingdb -c "\d outbox_messages"
```

---

## 🎯 Key Points

1. **This error is in the catch-all handler** - it means something wasn't handled gracefully
2. **The full exception details are in the logs** - copy them for diagnosis
3. **Most common cause** - PostgreSQL not running or migrations not applied
4. **Easiest first fix** - Restart Aspire AppHost
5. **Most permanent fix** - Verify migrations are applied to database

---

## 📞 Next Steps

1. **Check if PostgreSQL is running**
   ```bash
   docker ps | grep postgres
   ```

2. **Check Aspire Dashboard at https://localhost:17173**
   - Confirm all 3 resources show "Running" (green)
   - If red/yellow, restart AppHost

3. **Copy the full error from Worker logs**
   - Aspire Dashboard → Logs → BookingEngine.Worker

4. **Match error to table above and apply fix**

5. **Run verification test to confirm**

6. **If still stuck, enable debug logging and re-read logs**

---

## 📖 Related Documentation

- [E2E Testing Guide](./E2E_BOOKING_TEST_GUIDE.md) - Full E2E test walkthrough
- [E2E Troubleshooting](./TROUBLESHOOTING_E2E_FLOW.md) - Other E2E failures
- [E2E Quick Checklist](./E2E_QUICK_CHECKLIST.md) - Test execution checklist
- [Configuration Guide](./CONFIGURATION.md) - System configuration overview

---

## 💡 Tips

- **Worker polling interval:** Default 1 second. If you want to slow it down, check `appsettings.json`:
  ```json
  {
    "OutboxWorker": {
      "PollIntervalMilliseconds": 1000
    }
  }
  ```

- **Dead-lettering:** Messages that fail 5 times or have malformed JSON are marked as dead-lettered. Check:
  ```sql
  SELECT * FROM outbox_messages WHERE dead_lettered_at_utc IS NOT NULL;
  ```

- **Backoff strategy:** Exponential backoff on retry. See `OutboxBackoffPolicy.cs` for details.

- **Multi-tenant safety:** Worker queries ignore tenant filters (`IgnoreQueryFilters()`) to process all tenants.

---

## ✅ Success Indicators

Your system is working when:

1. ✅ All 3 Aspire resources show "Running"
2. ✅ `curl -k https://localhost:7046/health` returns healthy
3. ✅ Verification test shows `processed_at_utc NOT NULL` within 5 seconds
4. ✅ Aspire Worker logs show "Broadcasting [EventType] message [id]" 
5. ✅ No "Error while polling..." messages in Worker logs
6. ✅ SignalR clients receive "BookingUpdated" events

---

## 🎓 Learning Resources

- **Outbox Pattern:** See comments in `OutboxProcessorWorker.cs`
- **Worker Error Handling:** See exception handlers in `ProcessBatchAsync()` method
- **Payload Extraction:** See `OutboxPayloadExtractor.cs` for tenant ID extraction
- **API Broadcasting:** See `OutboxBroadcastEndpoints.cs` for SignalR integration
- **Full Architecture:** See `BookingsHub.cs` comments for data flow

---

**Last Updated:** November 2024  
**Version:** 1.0  
**Status:** Complete & Production-Ready
