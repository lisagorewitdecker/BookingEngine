# Outbox Backoff Testing: Utilities & Monitoring

This document provides **helpful utilities, test data templates, and monitoring queries** for testing and troubleshooting the outbox backoff mechanism.

---

## Table of Contents

1. [Quick SQL Snippets](#quick-sql-snippets)
2. [Creating Test Outbox Messages](#creating-test-outbox-messages)
3. [Live Monitoring Queries](#live-monitoring-queries)
4. [Worker Log Grep Patterns](#worker-log-grep-patterns)
5. [Database State Snapshots](#database-state-snapshots)
6. [Cleanup & Reset](#cleanup--reset)
7. [Performance & Efficiency](#performance--efficiency)

---

## Quick SQL Snippets

### View All Unprocessed Messages (At a Glance)

```sql
SELECT
    id,
    event_type,
    attempt_count,
    last_error,
    next_attempt_at_utc,
    dead_lettered_at_utc,
    'Ready' AS status
FROM outbox_messages
WHERE processed_at_utc IS NULL
ORDER BY occurred_at_utc DESC;
```

### Find Messages Ready to Retry (Eligible Now)

```sql
SELECT
    id,
    event_type,
    attempt_count,
    last_attempt_at_utc,
    'READY FOR RETRY NOW' AS status
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
  AND (next_attempt_at_utc IS NULL OR next_attempt_at_utc <= (now() AT TIME ZONE 'utc'))
ORDER BY occurred_at_utc DESC;
```

### Count Summary by Status

```sql
SELECT
    COUNT(*) AS total,
    COUNT(*) FILTER (WHERE processed_at_utc IS NOT NULL) AS processed,
    COUNT(*) FILTER (WHERE dead_lettered_at_utc IS NOT NULL) AS dead_lettered,
    COUNT(*) FILTER (WHERE processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL) AS pending,
    COUNT(*) FILTER (WHERE processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL AND attempt_count > 0) AS retrying,
    COUNT(*) FILTER (WHERE processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL AND attempt_count = 0) AS not_attempted
FROM outbox_messages;
```

### Check for Patterns (Most Common Errors)

```sql
SELECT
    COUNT(*) AS error_count,
    LEFT(last_error, 100) AS error_prefix,
    event_type
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND last_error IS NOT NULL
GROUP BY LEFT(last_error, 100), event_type
ORDER BY error_count DESC;
```

---

## Creating Test Outbox Messages

### Single Test Message (Generic)

```sql
INSERT INTO outbox_messages (
    id,
    tenant_id,
    event_type,
    payload,
    occurred_at_utc,
    created_at_utc
)
VALUES (
    gen_random_uuid(),
    '550e8400-e29b-41d4-a716-446655440000'::uuid,  -- Fixed tenant ID for testing
    'TestBroadcast',
    '{"testData": "value", "timestamp": "' || (now() AT TIME ZONE 'utc')::text || '"}',
    (now() AT TIME ZONE 'utc'),
    (now() AT TIME ZONE 'utc')
)
RETURNING id, event_type, occurred_at_utc;
```

### Multiple Test Messages (Batch Insert)

```sql
INSERT INTO outbox_messages (
    id,
    tenant_id,
    event_type,
    payload,
    occurred_at_utc,
    created_at_utc
)
SELECT
    gen_random_uuid(),
    '550e8400-e29b-41d4-a716-446655440000'::uuid,
    'BatchTest_' || (ROW_NUMBER() OVER (ORDER BY generate_series)),
    '{"batchNumber": ' || (ROW_NUMBER() OVER (ORDER BY generate_series)) || '}',
    (now() AT TIME ZONE 'utc'),
    (now() AT TIME ZONE 'utc')
FROM generate_series(1, 5)
RETURNING id, event_type;
```

### Pre-failed Message (Simulating Already Attempted)

```sql
INSERT INTO outbox_messages (
    id,
    tenant_id,
    event_type,
    payload,
    occurred_at_utc,
    created_at_utc,
    attempt_count,
    last_attempt_at_utc,
    next_attempt_at_utc,
    last_error
)
VALUES (
    gen_random_uuid(),
    '550e8400-e29b-41d4-a716-446655440000'::uuid,
    'PreFailedTest',
    '{"preFailedData": true}',
    (now() AT TIME ZONE 'utc') - interval '5 minutes',
    (now() AT TIME ZONE 'utc'),
    1,
    (now() AT TIME ZONE 'utc') - interval '2 seconds',
    (now() AT TIME ZONE 'utc') + interval '2 seconds',
    'Connection refused: Unable to connect to the remote server'
)
RETURNING id, attempt_count, next_attempt_at_utc;
```

### Dead-Lettered Message (Max Attempts Reached)

```sql
INSERT INTO outbox_messages (
    id,
    tenant_id,
    event_type,
    payload,
    occurred_at_utc,
    created_at_utc,
    attempt_count,
    last_attempt_at_utc,
    next_attempt_at_utc,
    dead_lettered_at_utc,
    last_error
)
VALUES (
    gen_random_uuid(),
    '550e8400-e29b-41d4-a716-446655440000'::uuid,
    'DeadLetteredTest',
    '{"deadLettered": true}',
    (now() AT TIME ZONE 'utc') - interval '10 minutes',
    (now() AT TIME ZONE 'utc'),
    5,
    (now() AT TIME ZONE 'utc') - interval '5 seconds',
    NULL,
    (now() AT TIME ZONE 'utc'),
    'Connection refused after 5 attempts'
)
RETURNING id, attempt_count, dead_lettered_at_utc;
```

---

## Live Monitoring Queries

### Real-Time Backoff Status (Refresh Every 5 Seconds)

```sql
-- Use this in a terminal with: watch -n 5 "psql bookingdb -c 'SELECT...'"
SELECT
    id::text AS message_id,
    event_type,
    attempt_count,
    CASE
        WHEN processed_at_utc IS NOT NULL THEN 'PROCESSED'
        WHEN dead_lettered_at_utc IS NOT NULL THEN 'DEAD-LETTERED'
        WHEN next_attempt_at_utc IS NULL THEN 'PENDING'
        WHEN (now() AT TIME ZONE 'utc') >= next_attempt_at_utc THEN 'READY NOW'
        ELSE 'BACKOFF'
    END AS current_status,
    EXTRACT(EPOCH FROM (next_attempt_at_utc - (now() AT TIME ZONE 'utc')))::int AS seconds_until_retry,
    last_error
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY next_attempt_at_utc NULLS FIRST
LIMIT 10;
```

### Monitor Retry Throughput (Last 30 Seconds)

```sql
SELECT
    COUNT(*) AS messages_attempted,
    COUNT(*) FILTER (WHERE last_error IS NOT NULL) AS messages_failed,
    COUNT(*) FILTER (WHERE processed_at_utc IS NOT NULL) AS messages_succeeded,
    MAX(last_attempt_at_utc) AS latest_attempt
FROM outbox_messages
WHERE last_attempt_at_utc >= (now() AT TIME ZONE 'utc') - interval '30 seconds';
```

### Track a Specific Message's Retry Journey

```sql
-- Replace 'YOUR_MESSAGE_ID' with the actual UUID
WITH message_history AS (
    SELECT
        id,
        event_type,
        attempt_count,
        last_attempt_at_utc,
        next_attempt_at_utc,
        dead_lettered_at_utc,
        processed_at_utc,
        last_error,
        (now() AT TIME ZONE 'utc') - last_attempt_at_utc AS time_since_last_attempt
    FROM outbox_messages
    WHERE id = 'YOUR_MESSAGE_ID'::uuid
)
SELECT * FROM message_history;
```

### Identify Messages Stuck in Backoff (Not Progressing)

```sql
-- Messages with old `last_attempt_at_utc` but still in backoff (future `next_attempt_at_utc`)
SELECT
    id,
    event_type,
    attempt_count,
    last_attempt_at_utc,
    next_attempt_at_utc,
    EXTRACT(EPOCH FROM (next_attempt_at_utc - last_attempt_at_utc))::int AS backoff_seconds,
    EXTRACT(EPOCH FROM ((now() AT TIME ZONE 'utc') - last_attempt_at_utc))::int AS seconds_since_last_attempt
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
  AND next_attempt_at_utc > (now() AT TIME ZONE 'utc')
ORDER BY last_attempt_at_utc DESC;
```

---

## Worker Log Grep Patterns

### Extract All Backoff Warnings

```bash
# In your worker logs/terminal, search for backoff mentions:
grep -i "backing off\|backoff until" worker.log
```

**Expected output:**
```
[warn] Outbox message xxxxxxxx-...aaaa failed; backing off until 2026-11-24T10:19:23Z.
```

### Find All Connection Errors

```bash
grep -i "connection error\|unable to connect\|httprequestexception" worker.log
```

### Track Attempts for a Specific Message

```bash
grep "xxxxxxxx-...aaaa" worker.log | grep -E "attempt|retry|backoff"
```

### Count Error Types

```bash
grep "attempt\|Connection error\|backing off" worker.log | wc -l
```

### Find Dead-Letter Events

```bash
grep -i "dead-lettered\|reached max attempts" worker.log
```

---

## Database State Snapshots

### Take a Snapshot of Current Outbox State

```sql
-- Create a snapshot table to compare before/after
CREATE TABLE outbox_snapshot_2026_11_24 AS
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
    (now() AT TIME ZONE 'utc') AS snapshot_time_utc
FROM outbox_messages;

-- Later, compare the snapshot to current state:
SELECT
    s.id,
    s.event_type,
    s.attempt_count AS snapshot_attempts,
    c.attempt_count AS current_attempts,
    s.next_attempt_at_utc AS snapshot_next_retry,
    c.next_attempt_at_utc AS current_next_retry,
    CASE
        WHEN c.processed_at_utc IS NOT NULL THEN 'RECOVERED'
        WHEN c.dead_lettered_at_utc IS NOT NULL THEN 'DEAD-LETTERED'
        WHEN c.attempt_count > s.attempt_count THEN 'RETRYING'
        ELSE 'UNCHANGED'
    END AS status_change
FROM outbox_snapshot_2026_11_24 s
LEFT JOIN outbox_messages c ON s.id = c.id
WHERE s.attempt_count > 0  -- Only show messages that failed
ORDER BY s.occurred_at_utc DESC;
```

---

## Cleanup & Reset

### Delete All Test Messages

```sql
DELETE FROM outbox_messages
WHERE event_type LIKE 'Test%'
   OR event_type LIKE 'BatchTest%'
   OR event_type LIKE 'PreFailedTest'
   OR event_type LIKE 'DeadLetteredTest';
```

### Clear Failed Attempts (Reset to Pending)

```sql
-- WARNING: Only do this if you want to reset retry state for testing!
UPDATE outbox_messages
SET
    attempt_count = 0,
    last_attempt_at_utc = NULL,
    next_attempt_at_utc = NULL,
    last_error = NULL,
    dead_lettered_at_utc = NULL
WHERE processed_at_utc IS NULL
  AND attempt_count > 0;
```

### Delete All Outbox Messages (Complete Reset)

```sql
-- WARNING: Destructive! Only for dev/test environments
DELETE FROM outbox_messages;

-- Verify:
SELECT COUNT(*) FROM outbox_messages;
```

### Restore a Dead-Lettered Message to Retryable State

```sql
-- For a specific message ID, clear the dead-letter flag
UPDATE outbox_messages
SET
    dead_lettered_at_utc = NULL,
    next_attempt_at_utc = (now() AT TIME ZONE 'utc'),
    last_error = NULL
WHERE id = 'YOUR_MESSAGE_ID'::uuid
RETURNING id, dead_lettered_at_utc, next_attempt_at_utc;
```

---

## Performance & Efficiency

### Index Verification (For Polling Performance)

```sql
-- Verify that the worker's polling query uses indexes efficiently:
-- The main query filters on: processed_at_utc, dead_lettered_at_utc, attempt_count, next_attempt_at_utc, occurred_at_utc

-- Check if indexes exist:
SELECT
    schemaname,
    tablename,
    indexname,
    indexdef
FROM pg_indexes
WHERE tablename = 'outbox_messages'
ORDER BY indexname;

-- Expected indexes:
-- - Composite index on (processed_at_utc, dead_lettered_at_utc, attempt_count, next_attempt_at_utc)
-- - Index on (attempt_count)
-- - Index on (next_attempt_at_utc)
-- - Index on (occurred_at_utc)
```

### Monitor Worker Polling Frequency

```sql
-- Count updates to outbox_messages in the last minute
SELECT
    COUNT(*) AS update_count,
    MAX(last_attempt_at_utc) AS latest_update
FROM outbox_messages
WHERE last_attempt_at_utc >= (now() AT TIME ZONE 'utc') - interval '1 minute';

-- If `update_count` matches expected poll intervals (e.g., ~60 for 1-second polls), worker is active
```

### Check Database Locks (During Testing)

```sql
-- See if any long-running queries or locks are blocking worker updates
SELECT
    l.pid,
    l.relation::regclass,
    l.mode,
    l.granted
FROM pg_locks l
WHERE l.relation::regclass::text = 'outbox_messages'
ORDER BY l.pid;
```

---

## Example: Full Test Flow (Copy & Paste)

### 1. Create a Test Message

```sql
INSERT INTO outbox_messages (id, tenant_id, event_type, payload, occurred_at_utc)
VALUES (
    'xxxxxxxx-yyyy-zzzz-wwww-tttttttttttt'::uuid,  -- Fixed for easy reference
    'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'::uuid,
    'FullTestFlow',
    '{"stage": 1}',
    (now() AT TIME ZONE 'utc')
);
```

### 2. Simulate First Failure

```sql
UPDATE outbox_messages
SET
    attempt_count = 1,
    last_attempt_at_utc = (now() AT TIME ZONE 'utc'),
    next_attempt_at_utc = (now() AT TIME ZONE 'utc') + interval '2 seconds',
    last_error = 'Connection refused: Unable to connect to the remote server'
WHERE id = 'xxxxxxxx-yyyy-zzzz-wwww-tttttttttttt'::uuid;
```

### 3. Check Backoff State

```sql
SELECT
    id,
    event_type,
    attempt_count,
    next_attempt_at_utc,
    (next_attempt_at_utc - (now() AT TIME ZONE 'utc')) AS time_until_retry
FROM outbox_messages
WHERE id = 'xxxxxxxx-yyyy-zzzz-wwww-tttttttttttt'::uuid;
```

### 4. Wait for Backoff to Expire (2+ seconds)

```bash
sleep 3
```

### 5. Simulate Second Failure (Updated Backoff)

```sql
UPDATE outbox_messages
SET
    attempt_count = 2,
    last_attempt_at_utc = (now() AT TIME ZONE 'utc'),
    next_attempt_at_utc = (now() AT TIME ZONE 'utc') + interval '4 seconds',
    last_error = 'Connection refused: Unable to connect to the remote server'
WHERE id = 'xxxxxxxx-yyyy-zzzz-wwww-tttttttttttt'::uuid;
```

### 6. Verify Backoff Doubled

```sql
SELECT attempt_count, next_attempt_at_utc FROM outbox_messages
WHERE id = 'xxxxxxxx-yyyy-zzzz-wwww-tttttttttttt'::uuid;
```

### 7. Mark as Successfully Processed (Recovery)

```sql
UPDATE outbox_messages
SET
    processed_at_utc = (now() AT TIME ZONE 'utc'),
    next_attempt_at_utc = NULL,
    last_error = NULL
WHERE id = 'xxxxxxxx-yyyy-zzzz-wwww-tttttttttttt'::uuid;
```

### 8. Verify Recovery

```sql
SELECT
    id,
    event_type,
    processed_at_utc,
    attempt_count,
    last_error
FROM outbox_messages
WHERE id = 'xxxxxxxx-yyyy-zzzz-wwww-tttttttttttt'::uuid;
```

---

## Troubleshooting Quick Links

| Issue | Solution |
|---|---|
| "Message never enters failed state" | Confirm API is actually stopped; check worker logs for poll activity |
| "Backoff not increasing" | Verify `OutboxBackoffPolicy.ComputeDelay()` logic; check `attempt_count` is incrementing |
| "Worker not picking up retries" | Confirm `next_attempt_at_utc <= now()` and worker is still running |
| "Dead-lettered message won't retry" | Expected behavior; requires manual flag clearing |
| "Timestamps off by hours" | Always use `now() AT TIME ZONE 'utc'` in queries; check DB timezone config |

---

## Next Steps

1. Use the **SQL snippets** above to create test data
2. Run the **live monitoring query** in a separate terminal while testing
3. Compare worker logs with **database state** to understand retry flow
4. Use **snapshot tables** to track changes before/after API stop/start cycles
5. Clean up test data with the **cleanup** queries when done

---

**For detailed step-by-step verification**, see: [`OUTBOX_BACKOFF_VERIFICATION_STEPS.md`](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)

**For quick checklist**, see: [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)

**For complete SQL queries**, see: [`OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)
