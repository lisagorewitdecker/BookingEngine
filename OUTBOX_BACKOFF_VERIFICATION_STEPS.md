# Outbox Backoff & Retry Mechanism: Step-by-Step Verification Guide

## Overview

This guide walks you through **hands-on manual testing** of the outbox backoff and retry mechanism. You'll deliberately break the API, observe the worker's retry behavior, and confirm recovery.

**Key Points:**
- All timestamps in `outbox_messages` are stored in **UTC**.
- Compare against **`now() AT TIME ZONE 'utc'`** in PostgreSQL to avoid timezone confusion.
- Backoff progression: `1s failure → 2s delay, 2nd failure → 4s delay, 3rd → 8s, 4th → 16s, 5th → 32s, 6th+ → 60s cap`
- Max attempts = **5** (hardcoded in `OutboxProcessorWorker.cs`)

---

## Prerequisites

Before starting, ensure:

1. ✅ **Aspire Dashboard is running**
   - `postgres` (bookingdb) is **running**
   - `worker` (BookingEngine.Worker.csproj) is **running**
   - `api` (BookingEngine.Api.csproj) is **running**

2. ✅ **At least one pending outbox message exists**
   - Create a test booking via the API, or manually insert a pending row:
   ```sql
   INSERT INTO outbox_messages (id, tenant_id, event_type, payload, occurred_at_utc)
   VALUES (gen_random_uuid(), gen_random_uuid(), 'BookingUpdated', '{}', now() AT TIME ZONE 'utc');
   ```

3. ✅ **Have a database query tool ready**
   - Use `psql`, pgAdmin, or any SQL IDE connected to `bookingdb`

---

## Step 1: Establish Baseline (All Services Running)

### Action
Run the **BASELINE** query from `OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`:

```sql
SELECT
    id,
    event_type,
    tenant_id,
    attempt_count,
    last_attempt_at_utc,
    next_attempt_at_utc,
    processed_at_utc,
    dead_lettered_at_utc,
    last_error,
    occurred_at_utc
FROM outbox_messages
WHERE processed_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;
```

### Expected Result
- If the API is running and healthy, you should see:
  - `processed_at_utc IS NOT NULL` → Message was successfully broadcast and cleared
  - `attempt_count = 0` or `1` (single attempt, success)
  - `next_attempt_at_utc IS NULL` (no retry scheduled)
  - `last_error IS NULL` (no errors)

**OR** (if testing an intentional pending message):
- `processed_at_utc IS NULL`
- `dead_lettered_at_utc IS NULL`
- `attempt_count = 0` (not yet attempted)
- `next_attempt_at_utc IS NULL` (waiting to be picked up)

---

## Step 2: Stop the API to Trigger Broadcast Failures

### Action
1. **Open Aspire Dashboard**
2. Find the **`api`** resource (BookingEngine.Api.csproj)
3. **Stop it** (or kill the Kestrel process)
   - Right-click → Stop (or Force Stop)
   - Or use `dotnet` CLI to stop the running instance
4. **Confirm** in Aspire that `api` shows **"Stopped"** or **"Finished"**

**IMPORTANT:** Do **NOT** stop `postgres` or `worker`!

### Verification
In Aspire or in your worker logs, you should see warnings like:
```
[warn] Connection error while broadcasting message {MessageId}...
[warn] Outbox message {MessageId} encountered connection error; backing off until {NextAttemptAtUtc}...
```

---

## Step 3: Observe First Retry Attempt & Backoff Assignment (Immediately After Failure)

### Action
Run this query **IMMEDIATELY** after stopping the API (within ~5 seconds):

```sql
SELECT
    id,
    event_type,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    next_attempt_at_utc,
    processed_at_utc,
    dead_lettered_at_utc,
    (next_attempt_at_utc - (now() AT TIME ZONE 'utc')) AS time_until_next_retry
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;
```

### Expected Result
For the message(s) that failed:
- ✅ **`attempt_count = 1`** (first failed attempt)
- ✅ **`last_error`** contains a connection error message (e.g., "Unable to connect to the remote server")
- ✅ **`last_attempt_at_utc`** is set to the current time (UTC)
- ✅ **`next_attempt_at_utc`** is ~2 seconds in the future (backoff for 1st failure)
- ✅ **`processed_at_utc IS NULL`** (not yet marked as processed)
- ✅ **`dead_lettered_at_utc IS NULL`** (not dead-lettered)
- ✅ **`time_until_next_retry`** shows a positive interval (e.g., `00:00:02`)

**Example:**
```
 id              | event_type | attempt_count | last_error                  | next_attempt_at_utc | time_until_next_retry
 xxxxxxxx-...    | Booking... |             1 | Unable to connect to remote | 2026-11-24T10:19:23Z| 00:00:02
```

---

## Step 4: Confirm Backoff Window (Message NOT Retried Until Timer Expires)

### Action
1. **Wait 1 second**
2. Run the same query again:

```sql
SELECT
    id,
    event_type,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    next_attempt_at_utc,
    (next_attempt_at_utc - (now() AT TIME ZONE 'utc')) AS time_until_retry,
    CASE 
        WHEN (now() AT TIME ZONE 'utc') < next_attempt_at_utc THEN 'BACKOFF ACTIVE'
        ELSE 'ELIGIBLE FOR RETRY'
    END AS retry_status
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;
```

### Expected Result
- ✅ **`attempt_count` stays at 1** (unchanged, no new attempt yet)
- ✅ **`last_attempt_at_utc` unchanged** (same timestamp as before)
- ✅ **`next_attempt_at_utc` unchanged** (same timestamp as before)
- ✅ **`time_until_retry`** still positive but smaller (now ~1 second remaining)
- ✅ **`retry_status = 'BACKOFF ACTIVE'`** (message waiting in backoff window)

**Key Insight:** The worker polls every 1 second by default, but it **skips** this message because `now() < next_attempt_at_utc`.

---

## Step 5: Wait for Backoff Window to Expire

### Action
1. **Wait until `next_attempt_at_utc <= now()` UTC**
   - If `next_attempt_at_utc` was 10:19:23Z, wait until at least 10:19:23Z (and check the logs)
2. The worker polls every ~1 second, so it should pick up the message within 1-2 seconds
3. Watch worker logs for a new warning:
   ```
   [warn] Connection error while broadcasting message {MessageId} (attempt 2/5)...
   [warn] Outbox message {MessageId} failed; backing off until {NextAttemptAtUtc}...
   ```

---

## Step 6: Observe Second Retry Attempt & Incremented Backoff

### Action
Once the worker has attempted the second retry (check logs), run:

```sql
SELECT
    id,
    event_type,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    next_attempt_at_utc,
    (next_attempt_at_utc - (now() AT TIME ZONE 'utc')) AS time_until_next_retry
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;
```

### Expected Result
- ✅ **`attempt_count = 2`** (incremented from 1)
- ✅ **`last_attempt_at_utc`** updated to the new attempt time
- ✅ **`next_attempt_at_utc`** is now ~4 seconds further out (backoff for 2nd failure = 4s)
- ✅ **`last_error`** updated to the latest failure message

**Backoff Timeline Verification:**
```
Attempt 1 failure (now = 10:19:21Z)
  → next_attempt_at_utc = 10:19:23Z (now + 2 seconds)

[Wait until 10:19:23Z, worker picks up and fails again]
  Attempt 2 failure (now = 10:19:23Z)
  → next_attempt_at_utc = 10:19:27Z (now + 4 seconds)

[Continue this pattern...]
```

---

## Step 7: (Optional) Continue Backoff Progression Through 5 Attempts

### Action
Repeat Steps 5 & 6 for each subsequent attempt:
- **Attempt 3**: Wait 4 seconds, observe `attempt_count = 3`, `next_attempt_at_utc = now + 8s`
- **Attempt 4**: Wait 8 seconds, observe `attempt_count = 4`, `next_attempt_at_utc = now + 16s`
- **Attempt 5**: Wait 16 seconds, observe `attempt_count = 5`, `next_attempt_at_utc = now + 32s`

Or, to speed up testing, you can:
- **Temporarily reduce the backoff multiplier** in `OutboxBackoffPolicy.cs` during development
- Use a shorter `PollIntervalMilliseconds` in configuration

---

## Step 8: Confirm Dead-Lettering After Max Attempts

### Action
Let the message reach `attempt_count = 5` (or wait 1-2 minutes for the full backoff).

Then run:

```sql
SELECT
    id,
    event_type,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    dead_lettered_at_utc,
    next_attempt_at_utc,
    'Dead-lettered - no retry' AS status
FROM outbox_messages
WHERE dead_lettered_at_utc IS NOT NULL
ORDER BY dead_lettered_at_utc DESC
LIMIT 10;
```

### Expected Result
- ✅ **`attempt_count = 5`** (reached max attempts)
- ✅ **`dead_lettered_at_utc IS NOT NULL`** (timestamp of when it was quarantined)
- ✅ **`next_attempt_at_utc IS NULL`** (no future retry scheduled—message is gone)
- ✅ **`last_error`** contains the final connection error message

**Worker Log Entry:**
```
[error] Outbox message {OutboxId} ({EventType}) reached max attempts (5) and was dead-lettered.
```

---

## Step 9: Restart the API and Confirm Recovery

### Action
1. **Open Aspire Dashboard**
2. Find the **`api`** resource
3. **Start it** (or restart Kestrel)
   - Right-click → Start
   - Or use `dotnet run` to restart
4. **Confirm** in Aspire that `api` shows **"Running"**

---

## Step 10: Observe Automatic Retry & Successful Processing

### Action
Once the API is running, wait for the next eligible retry:
- If a message has `next_attempt_at_utc <= now()` and is not dead-lettered, the worker will attempt to broadcast it again
- This time, the broadcast succeeds (API is running)

Then run:

```sql
SELECT
    id,
    event_type,
    processed_at_utc,
    dead_lettered_at_utc,
    attempt_count,
    last_error,
    next_attempt_at_utc,
    CASE
        WHEN processed_at_utc IS NOT NULL THEN 'Successfully processed'
        WHEN dead_lettered_at_utc IS NOT NULL THEN 'Dead-lettered (quarantined)'
        ELSE 'Waiting for retry'
    END AS final_status
FROM outbox_messages
WHERE id = 'YOUR_MESSAGE_ID_HERE'::uuid;
```

### Expected Result
For previously failing (but not dead-lettered) messages:
- ✅ **`processed_at_utc IS NOT NULL`** (timestamp of successful broadcast)
- ✅ **`dead_lettered_at_utc IS NULL`** (no quarantine—message recovered)
- ✅ **`last_error IS NULL`** (error cleared)
- ✅ **`next_attempt_at_utc IS NULL`** (no future retry needed)
- ✅ **`final_status = 'Successfully processed'`**

For already dead-lettered messages:
- ✅ **`dead_lettered_at_utc IS NOT NULL`** (remains quarantined)
- ✅ **`processed_at_utc IS NULL`** (message was never recovered)
- ✅ **`final_status = 'Dead-lettered (quarantined)'`** (manual intervention required to retry)

**Worker Log Entry (Successful Broadcast):**
```
[info] Outbox message {MessageId} ({EventType}) processed successfully.
```

---

## Troubleshooting

### "My message never reached the backoff state"
- **Check:** Is the worker actually running? Look at worker logs for polling activity.
- **Check:** Is the API actually stopped? Try `curl http://localhost:5000/health` (or the correct port)—it should fail.
- **Check:** Is the message being inserted with the correct format? Use the payload inspection query to view it.

### "Timestamps are off by several hours"
- **Check:** Confirm your database is using UTC: `SELECT now() AT TIME ZONE 'utc';`
- **Check:** When comparing timestamps, **always use `now() AT TIME ZONE 'utc'`** in SQL.
- **Check:** Your application's `DateTimeOffset.UtcNow` should produce UTC timestamps.

### "attempt_count incremented too quickly"
- **Check:** Your `OutboxWorkerOptions.PollIntervalMilliseconds` might be very low (e.g., 100ms).
- **Check:** Backoff expiration times in `OutboxBackoffPolicy`—if `ComputeDelay` returns 0 or negative, the message will retry immediately.

### "Message was dead-lettered but I wanted to test more retries"
- **Fix:** Insert a new test message with a valid connection target, or temporarily increase `maxAttempts` in the worker code.
- **Fix:** Temporarily reduce backoff multipliers in `OutboxBackoffPolicy` to speed up testing.

---

## Summary of Backoff Progression

| Attempt | Failure Result | Expected Backoff | next_attempt_at_utc |
|---------|---|---|---|
| 1 | Connection Error | 2 seconds | now + 2s |
| 2 | Connection Error | 4 seconds | now + 4s |
| 3 | Connection Error | 8 seconds | now + 8s |
| 4 | Connection Error | 16 seconds | now + 16s |
| 5 | Connection Error | 32 seconds | now + 32s |
| 5 | Failure (Max Reached) | — | **Dead-Lettered** |

---

## Quick Command Reference

### Stop the API
```bash
# In Aspire, right-click on "api" and select "Stop"
# Or kill the Kestrel process directly
ps aux | grep -i "BookingEngine.Api"
kill -9 <PID>
```

### Start the API
```bash
# In Aspire, right-click on "api" and select "Start"
# Or run from the CLI
cd src/BookingEngine.Api && dotnet run
```

### Create a Test Outbox Message
```sql
INSERT INTO outbox_messages (id, tenant_id, event_type, payload, occurred_at_utc)
VALUES (
    gen_random_uuid(),
    gen_random_uuid(),
    'TestEvent',
    '{"testData": "value"}',
    now() AT TIME ZONE 'utc'
);
```

### Check Worker Logs (if using Aspire)
- Aspire Dashboard → `worker` resource → Logs tab
- Watch for `[warn]` and `[error]` entries mentioning "Outbox", "Connection error", or "backing off"

---

## Next Steps

After completing this verification:
1. ✅ Confirm all backoff behavior is working as expected
2. ✅ Verify dead-lettering occurs after max attempts
3. ✅ Ensure automatic recovery when the API comes back online
4. ✅ Document any deviations from the expected timeline
5. ✅ Consider adjusting backoff multipliers for production (currently 2s, 4s, 8s, 16s, 32s, capped at 60s)
6. ✅ Set up monitoring/alerting for `dead_lettered_at_utc IS NOT NULL` rows (requires manual intervention)

---

## Related Files

- **Implementation**: [`src/BookingEngine.Worker/OutboxProcessorWorker.cs`](../src/BookingEngine.Worker/OutboxProcessorWorker.cs)
- **Backoff Policy**: [`src/BookingEngine.Worker/OutboxBackoffPolicy.cs`](../src/BookingEngine.Worker/OutboxBackoffPolicy.cs)
- **SQL Queries**: [`OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)
- **Migration**: [`src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs`](../src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs)
- **Unit Tests**: [`tests/BookingEngine.UnitTests/OutboxBackoffPolicyTests.cs`](../tests/BookingEngine.UnitTests/OutboxBackoffPolicyTests.cs)
- **Integration Tests**: [`tests/BookingEngine.UnitTests/OutboxBackoffIntegrationTests.cs`](../tests/BookingEngine.UnitTests/OutboxBackoffIntegrationTests.cs)
