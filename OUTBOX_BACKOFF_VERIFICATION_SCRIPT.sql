-- ============================================================================
-- OUTBOX BACKOFF & RETRY VERIFICATION SCRIPT
-- ============================================================================
-- This script provides SQL queries to verify the outbox backoff and retry
-- mechanism as it progresses through each step of the manual testing workflow.
--
-- **IMPORTANT:** All timestamps in the outbox_messages table are stored in UTC.
-- Always compare against UTC timestamps in PostgreSQL: now() AT TIME ZONE 'utc'
-- ============================================================================

-- ============================================================================
-- 1. BASELINE: Check Overall Outbox Health
-- ============================================================================
-- Run this FIRST to see the overall state of outbox messages.
-- Expected: Shows all unprocessed, non-dead-lettered messages with their retry state.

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
    occurred_at_utc,
    created_at_utc
FROM outbox_messages
WHERE processed_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;


-- ============================================================================
-- 2. IMMEDIATE POST-FAILURE: After API Stops & Worker Attempts First Broadcast
-- ============================================================================
-- Run this IMMEDIATELY after stopping the API and observing the first failure
-- in worker logs. The message should show:
--   - attempt_count = 1
--   - last_error = contains the connection error message
--   - next_attempt_at_utc = future timestamp (now + 2 seconds for 1st failure)
--   - processed_at_utc = NULL (not yet processed)
--   - dead_lettered_at_utc = NULL (not dead-lettered yet)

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


-- ============================================================================
-- 3. BACKOFF WINDOW: During Scheduled Backoff (Before next_attempt_at_utc)
-- ============================================================================
-- Run this MULTIPLE TIMES during the backoff window (before next_attempt_at_utc).
-- Expected: attempt_count stays stable, next_attempt_at_utc unchanged.
-- The message should NOT be retried until (now() >= next_attempt_at_utc).

SELECT
    id,
    event_type,
    attempt_count,
    last_attempt_at_utc,
    next_attempt_at_utc,
    (now() AT TIME ZONE 'utc') AS current_time_utc,
    (next_attempt_at_utc - (now() AT TIME ZONE 'utc')) AS time_until_retry,
    CASE 
        WHEN next_attempt_at_utc IS NULL THEN 'No retry scheduled'
        WHEN (now() AT TIME ZONE 'utc') < next_attempt_at_utc THEN 'Within backoff window'
        ELSE 'Ready to retry'
    END AS retry_status
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;


-- ============================================================================
-- 4. BACKOFF EXPIRATION: After next_attempt_at_utc Elapses
-- ============================================================================
-- Run this ONCE after waiting for next_attempt_at_utc to pass.
-- Within seconds, the worker should pick up the message again and increment
-- attempt_count to 2, and set next_attempt_at_utc further out (now + 4 seconds).

-- Before the second attempt is picked up:
SELECT
    id,
    event_type,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    next_attempt_at_utc,
    (now() AT TIME ZONE 'utc') AS current_time_utc,
    CASE 
        WHEN next_attempt_at_utc <= (now() AT TIME ZONE 'utc') THEN 'ELIGIBLE FOR RETRY'
        ELSE 'Still in backoff'
    END AS retry_eligibility
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;


-- ============================================================================
-- 5. SECOND RETRY ATTEMPT: After Worker Processes the Second Attempt
-- ============================================================================
-- Expected: attempt_count = 2, next_attempt_at_utc = now + 4 seconds

SELECT
    id,
    event_type,
    attempt_count,
    last_error,
    last_attempt_at_utc,
    next_attempt_at_utc,
    (next_attempt_at_utc - (now() AT TIME ZONE 'utc')) AS time_until_retry
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;


-- ============================================================================
-- 6. VERIFY BACKOFF PROGRESSION: All Failed Attempts
-- ============================================================================
-- Shows the complete progression of a single message's retry attempts.
-- Expected backoff timeline:
--   Attempt 1 (failure) → next_attempt after 2 seconds
--   Attempt 2 (failure) → next_attempt after 4 seconds
--   Attempt 3 (failure) → next_attempt after 8 seconds
--   Attempt 4 (failure) → next_attempt after 16 seconds
--   Attempt 5 (failure) → next_attempt after 32 seconds (or dead-lettered if max reached)

SELECT
    id,
    event_type,
    attempt_count,
    last_attempt_at_utc,
    next_attempt_at_utc,
    dead_lettered_at_utc,
    last_error,
    CASE
        WHEN attempt_count = 1 THEN '2 seconds expected'
        WHEN attempt_count = 2 THEN '4 seconds expected'
        WHEN attempt_count = 3 THEN '8 seconds expected'
        WHEN attempt_count = 4 THEN '16 seconds expected'
        WHEN attempt_count = 5 THEN '32 seconds expected or dead-lettered'
    END AS expected_backoff
FROM outbox_messages
WHERE processed_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 10;


-- ============================================================================
-- 7. MAX ATTEMPTS & DEAD-LETTERING: Confirm Quarantine
-- ============================================================================
-- Run this after allowing a message to reach max attempts (5 attempts).
-- Expected: attempt_count = 5, dead_lettered_at_utc IS NOT NULL,
--           next_attempt_at_utc IS NULL (no future retry scheduled)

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


-- ============================================================================
-- 8. RECOVERY: After API Restart - Messages Should Be Reprocessed
-- ============================================================================
-- Run this AFTER restarting the API and waiting for the next eligible retry.
-- Expected: Previously failing rows transition to processed_at_utc IS NOT NULL,
--           next_attempt_at_utc IS NULL, last_error IS NULL
-- Note: Dead-lettered rows (dead_lettered_at_utc IS NOT NULL) remain quarantined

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
WHERE processed_at_utc IS NOT NULL OR dead_lettered_at_utc IS NOT NULL
ORDER BY processed_at_utc DESC NULLS LAST
LIMIT 20;


-- ============================================================================
-- 9. UTILITY: Filter by Message ID for Deep Inspection
-- ============================================================================
-- Replace 'YOUR_MESSAGE_ID' with an actual message ID to drill down on a 
-- specific message's complete retry history and state.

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
    payload,
    occurred_at_utc,
    created_at_utc
FROM outbox_messages
WHERE id = 'YOUR_MESSAGE_ID'::uuid;


-- ============================================================================
-- 10. UTILITY: Payload Inspection for Specific Message
-- ============================================================================
-- Inspect the actual JSON payload for a specific message.
-- This helps verify that malformed payloads are detected and dead-lettered.

SELECT
    id,
    event_type,
    payload,
    attempt_count,
    dead_lettered_at_utc,
    last_error
FROM outbox_messages
WHERE processed_at_utc IS NULL
  AND dead_lettered_at_utc IS NULL
ORDER BY occurred_at_utc DESC
LIMIT 5;


-- ============================================================================
-- 11. VERIFY UTC TIMESTAMPS: Confirm Time Zone Handling
-- ============================================================================
-- Ensures all stored timestamps are interpreted correctly as UTC.
-- If you see unexpected times, check that your database connection
-- is using UTC or that you're comparing with AT TIME ZONE 'utc'.

SELECT
    'DB Server Time (UTC)' AS label,
    (now() AT TIME ZONE 'utc')::text AS time,
    'UTC' AS timezone
UNION ALL
SELECT
    'Latest Outbox Timestamp (UTC)',
    max(last_attempt_at_utc)::text,
    'UTC'
FROM outbox_messages;


-- ============================================================================
-- 12. QUICK SUMMARY: Current Outbox State
-- ============================================================================
-- One-liner to get the complete picture at a glance.

SELECT
    COUNT(*) FILTER (WHERE processed_at_utc IS NOT NULL) AS processed,
    COUNT(*) FILTER (WHERE dead_lettered_at_utc IS NOT NULL) AS dead_lettered,
    COUNT(*) FILTER (WHERE processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL) AS pending,
    AVG(COALESCE(attempt_count, 0)) FILTER (WHERE processed_at_utc IS NULL) AS avg_attempts_pending,
    MAX(COALESCE(attempt_count, 0)) AS max_attempt_count
FROM outbox_messages;
