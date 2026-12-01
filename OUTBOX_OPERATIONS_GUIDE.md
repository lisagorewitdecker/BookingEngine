# Outbox Dead-Letter Queue Operational Queries

## Quick Status Check

```sql
-- See a summary of outbox message processing status
SELECT
    CASE
        WHEN processed_at_utc IS NOT NULL THEN 'Processed'
        WHEN dead_lettered_at_utc IS NOT NULL THEN 'Dead-Lettered'
        WHEN attempt_count >= 5 THEN 'Attempt limit reached (check)'
        WHEN attempt_count > 0 AND next_attempt_at_utc > NOW() THEN 'Retrying (scheduled)'
        WHEN attempt_count > 0 THEN 'Retrying (eligible)'
        ELSE 'Pending'
    END AS status,
    COUNT(*) AS count,
    MIN(occurred_at_utc) AS oldest_message,
    MAX(occurred_at_utc) AS newest_message
FROM outbox_messages
GROUP BY 1
ORDER BY 2 DESC;
```

**Expected Output (Healthy System):**
```
     status      | count |      oldest_message      |     newest_message      
-----------------+-------+--------------------------+--------------------------
 Processed       |  2847 | 2026-11-20 10:30:00+00  | 2026-11-22 16:00:00+00
 Pending         |     3 | 2026-11-22 15:58:00+00  | 2026-11-22 16:02:00+00
 Dead-Lettered   |     0 | null                    | null
```

---

## Inspect Pending and Retrying Messages

The worker selects only rows where `processed_at_utc` and `dead_lettered_at_utc` are null, `attempt_count` is below 5, and `next_attempt_at_utc` is null or due. It does not claim rows durably before sending, so do not use concurrent workers as a safe way to coordinate manual recovery.

```sql
SELECT
    id,
    tenant_id,
    event_type,
    attempt_count,
    last_attempt_at_utc,
    next_attempt_at_utc,
    last_error,
    CASE
        WHEN attempt_count >= 5 THEN 'Excluded: attempt limit reached'
        WHEN attempt_count = 0 THEN 'Pending'
        WHEN next_attempt_at_utc IS NOT NULL AND next_attempt_at_utc > NOW() THEN 'Retry scheduled'
        ELSE 'Retry eligible'
    END AS worker_state
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc ASC
LIMIT 100;
```

The worker's maximum is currently 5 attempts. Malformed JSON and HTTP 400 responses are dead-lettered immediately; transient failures use exponential backoff capped at 60 seconds. A row at or above the attempt limit without `dead_lettered_at_utc` set is not eligible for polling and should be investigated rather than blindly reset.

---

## Inspect Dead-Lettered Messages

```sql
-- Find all messages that could not be delivered after max attempts
SELECT
    id,
    event_type,
    tenant_id,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    dead_lettered_at_utc,
    occurred_at_utc,
    EXTRACT(EPOCH FROM (dead_lettered_at_utc - occurred_at_utc)) as seconds_until_dead_lettered
FROM outbox_messages
WHERE dead_lettered_at_utc IS NOT NULL
ORDER BY dead_lettered_at_utc DESC
LIMIT 20;
```

**Key Columns to Examine:**
- **`last_error`** — Root cause (malformed JSON, timeout, etc.)
- **`attempt_count`** — Transient failures are dead-lettered at 5 attempts; malformed JSON and HTTP 400 responses can be dead-lettered earlier.
- **`seconds_until_dead_lettered`** — Time from creation to failure

---

## Find Pending Messages Stuck in Retry Loop

```sql
-- Messages still being retried but have been pending for >1 hour
SELECT
    id,
    event_type,
    tenant_id,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    occurred_at_utc,
    NOW() - last_attempt_at_utc as time_since_last_attempt,
    NOW() - occurred_at_utc as total_pending_time
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
  AND NOW() - occurred_at_utc > INTERVAL '1 hour'
ORDER BY last_attempt_at_utc DESC;
```

**When to Investigate:**
- If `attempt_count` is still low (< 3) but message is very old → worker may be blocked
- If `last_attempt_at_utc` is stale (> 10 minutes ago) → worker may be stuck connecting to hub

---

## Diagnostic: Error Categories in Dead-Letter Queue

```sql
-- Group dead-lettered messages by error type to identify patterns
SELECT
    LEFT(last_error, 100) as error_prefix,
    COUNT(*) as count,
    MIN(dead_lettered_at_utc) as first_occurrence,
    MAX(dead_lettered_at_utc) as latest_occurrence,
    ARRAY_AGG(DISTINCT event_type) as affected_event_types
FROM outbox_messages
WHERE dead_lettered_at_utc IS NOT NULL
GROUP BY 1
ORDER BY 2 DESC;
```

**Common Patterns:**
- **"Unexpected token"** → Malformed JSON in payload
- **"HttpRequestException"** → Network/SSL issue (may retry after fix)
- **"not in the 'Connected' State"** → Hub connection lost (should eventually succeed)

---

## Recovery: Requeue One Dead-Lettered Message

Only proceed after diagnosing and fixing the cause, identifying the message by both its `id` and `tenant_id`, and stopping **all** outbox worker instances. The worker does not durably claim rows before broadcasting; leaving any worker active can race this update and cause duplicate delivery. Review the selected row and the `RETURNING` output. This transaction ends with `ROLLBACK` by default; change it to `COMMIT` only after review.

```sql
BEGIN;

-- Confirm the exact message and lock it for this transaction.
SELECT id, tenant_id, event_type, attempt_count, last_error, dead_lettered_at_utc, processed_at_utc
FROM outbox_messages
WHERE id = 'REPLACE_WITH_MESSAGE_UUID'::uuid
  AND tenant_id = 'REPLACE_WITH_TENANT_UUID'::uuid
FOR UPDATE;

UPDATE outbox_messages
SET
    dead_lettered_at_utc = NULL,
    attempt_count = 0,
    last_error = NULL,
    last_attempt_at_utc = NULL,
    next_attempt_at_utc = NULL
WHERE id = 'REPLACE_WITH_MESSAGE_UUID'::uuid
  AND tenant_id = 'REPLACE_WITH_TENANT_UUID'::uuid
  AND processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NOT NULL
RETURNING id, tenant_id, event_type, attempt_count, dead_lettered_at_utc, next_attempt_at_utc;

ROLLBACK;
```

The `UPDATE` must return exactly one row. If it returns zero or more than one, keep the transaction rolled back and investigate. After an explicitly reviewed commit, the worker can retry the message from attempt 0; a malformed payload or HTTP 400 will be dead-lettered again immediately.

---

## Recovery: Expedite One Scheduled Retry

Use only when the message is known to be safe to redeliver and the underlying issue is fixed. Stop **all** outbox workers first for the same no-durable-claim reason. This preserves the attempt count and error history, and only changes a future retry time to now. It does not recover rows already processed, dead-lettered, or at the attempt limit.

```sql
BEGIN;

SELECT id, tenant_id, event_type, attempt_count, last_error, next_attempt_at_utc
FROM outbox_messages
WHERE id = 'REPLACE_WITH_MESSAGE_UUID'::uuid
  AND tenant_id = 'REPLACE_WITH_TENANT_UUID'::uuid
  AND processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
FOR UPDATE;

UPDATE outbox_messages
SET next_attempt_at_utc = NOW()
WHERE id = 'REPLACE_WITH_MESSAGE_UUID'::uuid
  AND tenant_id = 'REPLACE_WITH_TENANT_UUID'::uuid
  AND processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
  AND attempt_count > 0
  AND attempt_count < 5
  AND next_attempt_at_utc > NOW()
RETURNING id, tenant_id, event_type, attempt_count, last_error, next_attempt_at_utc;

ROLLBACK;
```

Review that exactly one expected row is returned and change `ROLLBACK` to `COMMIT` only after explicit approval. If a pending row is already due but not being processed, diagnose worker health instead of repeatedly changing its schedule. Do not bulk-reset dead-lettered messages; handle them individually after reviewing the cause and duplicate-delivery risk.

---

## Monitoring: Dead-Letter Rate

```sql
-- Track how many messages were dead-lettered in the last 24 hours
SELECT
    DATE_TRUNC('hour', dead_lettered_at_utc) as hour,
    COUNT(*) as messages_dead_lettered,
    COUNT(DISTINCT event_type) as unique_event_types,
    ARRAY_AGG(DISTINCT LEFT(last_error, 50)) as error_samples
FROM outbox_messages
WHERE dead_lettered_at_utc >= NOW() - INTERVAL '24 hours'
GROUP BY 1
ORDER BY 1 DESC;
```

**Alert Thresholds (Recommended):**
- 🟡 **Warning:** >10 dead-lettered messages in 1 hour
- 🔴 **Critical:** >50 dead-lettered messages in 1 hour

---

## Maintenance: Archive Old Dead-Lettered Messages

```sql
-- Create a backup table for archival
CREATE TABLE outbox_messages_archive AS
SELECT * FROM outbox_messages
WHERE dead_lettered_at_utc IS NOT NULL
  AND dead_lettered_at_utc < NOW() - INTERVAL '30 days';

-- Then delete from main table (after backup!)
DELETE FROM outbox_messages
WHERE dead_lettered_at_utc IS NOT NULL
  AND dead_lettered_at_utc < NOW() - INTERVAL '30 days';

-- Verify archive
SELECT COUNT(*) FROM outbox_messages_archive;
SELECT COUNT(*) FROM outbox_messages WHERE dead_lettered_at_utc IS NOT NULL;
```

**Before archiving:**
1. Backup the entire database
2. Verify the archive table contains the expected rows
3. Test that a row in the archive can be restored if needed

---

## Performance: Index Usage

```sql
-- Check if the pending messages index is being used efficiently
EXPLAIN ANALYZE
SELECT id, tenant_id, event_type, payload, occurred_at_utc, 
       attempt_count, last_attempt_at_utc, last_error, dead_lettered_at_utc
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
  AND attempt_count < 5
ORDER BY occurred_at_utc ASC
LIMIT 50;
```

**Expected Plan (Healthy):**
- Uses index `ix_outbox_messages_pending`
- Filter `processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL` applied
- Low row count scanned (should be close to LIMIT 50)

**Warning Signs:**
- Seq Scan on outbox_messages (table scan instead of index)
- High "Rows" in plan (indicates filtering not happening at index level)
- If this happens, run `REINDEX TABLE outbox_messages;`

---

## Troubleshooting: Why Isn't My Message Processing?

```sql
-- For a specific message, trace its journey
WITH msg AS (
    SELECT 
        id, 
        event_type, 
        tenant_id,
        payload,
        occurred_at_utc,
        processed_at_utc,
        dead_lettered_at_utc,
        attempt_count,
        last_error,
        last_attempt_at_utc
    FROM outbox_messages 
    WHERE id = 'your-message-uuid'
)
SELECT 
    CASE 
        WHEN processed_at_utc IS NOT NULL THEN 'SUCCESS: Message was processed at ' || processed_at_utc
        WHEN dead_lettered_at_utc IS NOT NULL THEN 'DEAD-LETTERED: Failed at ' || dead_lettered_at_utc || ' after ' || attempt_count || ' attempts. Last error: ' || last_error
        WHEN last_attempt_at_utc IS NOT NULL THEN 'RETRYING: ' || attempt_count || ' attempts so far. Last attempt at ' || last_attempt_at_utc || '. Last error: ' || last_error
        ELSE 'PENDING: Never attempted (might be queued for next poll)'
    END as status,
    *
FROM msg;
```

**Example Output (Dead-Lettered):**
```
status: DEAD-LETTERED: Failed at 2026-11-22 15:45:30.123456+00 after 5 attempts. Last error: Unexpected end of JSON input
```

---

## Co-Authored-By
Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>
