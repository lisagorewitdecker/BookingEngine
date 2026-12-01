# Outbox Backoff Verification: Visual Guide & Timeline

## 📊 Visual Timeline of Backoff Behavior

This document provides **visual representations** of how the outbox backoff mechanism progresses during testing.

---

## Timeline: Normal Failure → Backoff → Recovery

```
TIME     EVENT                            DB STATE
════════════════════════════════════════════════════════════════════════════════════

00:00    ✓ API is running
         ✓ Worker polling active
         ✓ Message inserted
         
         outbox_messages state:
         ├─ processed_at = NULL
         ├─ attempt_count = 0
         ├─ next_attempt_at = NULL
         └─ dead_lettered_at = NULL

00:01    ✓ API STOPS
         ✗ Worker attempts broadcast
         ✗ Connection error (Unable to connect to remote server)
         
         outbox_messages state:
         ├─ processed_at = NULL
         ├─ attempt_count = 1 ← INCREMENTED
         ├─ last_attempt_at = 00:01
         ├─ next_attempt_at = 00:03 ← BACKOFF: now + 2s
         ├─ last_error = "Connection refused..."
         └─ dead_lettered_at = NULL

00:02    ⏸️  BACKOFF WINDOW ACTIVE
         ⏭️  Worker polls but SKIPS this message
            (now < next_attempt_at, so it's not eligible)
         
         outbox_messages state: (UNCHANGED)
         ├─ processed_at = NULL
         ├─ attempt_count = 1
         ├─ last_attempt_at = 00:01
         ├─ next_attempt_at = 00:03 ← Still waiting
         ├─ last_error = "Connection refused..."
         └─ dead_lettered_at = NULL

00:03    ✗ Timer expires (now >= next_attempt_at)
         ✗ Worker attempts broadcast AGAIN
         ✗ Connection error
         
         outbox_messages state:
         ├─ processed_at = NULL
         ├─ attempt_count = 2 ← INCREMENTED AGAIN
         ├─ last_attempt_at = 00:03
         ├─ next_attempt_at = 00:07 ← BACKOFF DOUBLED: now + 4s
         ├─ last_error = "Connection refused..."
         └─ dead_lettered_at = NULL

00:04    ⏸️  BACKOFF WINDOW ACTIVE (now smaller than before)
         ⏭️  Worker polls but SKIPS this message
            (now < next_attempt_at)
         
         outbox_messages state: (UNCHANGED)

00:07    ✗ Timer expires again (now >= next_attempt_at)
         ✗ Worker attempts broadcast AGAIN
         ✗ Connection error
         
         outbox_messages state:
         ├─ processed_at = NULL
         ├─ attempt_count = 3
         ├─ last_attempt_at = 00:07
         ├─ next_attempt_at = 00:15 ← BACKOFF TRIPLED: now + 8s
         ├─ last_error = "Connection refused..."
         └─ dead_lettered_at = NULL

...      [Similar pattern repeats for attempts 4 and 5]...

00:15    ✗ Timer expires (attempt 4)
         ├─ attempt_count = 4
         ├─ next_attempt_at = 00:31 ← now + 16s

00:31    ✗ Timer expires (attempt 5)
         ├─ attempt_count = 5
         ├─ next_attempt_at = NULL ← DEAD-LETTERED INSTEAD OF BACKOFF
         ├─ dead_lettered_at = 00:31 ← QUARANTINED

00:32    ✓ API RESTARTS
         ✓ Worker polling continues
         (Dead-lettered message is SKIPPED by worker)
         
         Previous messages with attempt_count < 5 that were in backoff:
         └─ [Would have been retried here, but only had 1-4 attempts]

00:40    ✓ Next retry tick for non-dead-lettered messages
         ✓ Worker attempts broadcast AGAIN
         ✓ SUCCESSFUL! API is running now
         
         outbox_messages state:
         ├─ processed_at = 00:40 ← MARKED AS PROCESSED
         ├─ attempt_count = X (unchanged, was last value)
         ├─ last_attempt_at = 00:40 ← Updated to success time
         ├─ next_attempt_at = NULL ← CLEARED (no retry needed)
         ├─ last_error = NULL ← CLEARED
         └─ dead_lettered_at = NULL

════════════════════════════════════════════════════════════════════════════════════
```

---

## Backoff Progression Chart

```
Attempt #  | Failure Result       | Backoff Delay  | Total Time Elapsed
════════════════════════════════════════════════════════════════════════════
   1       | Connection Error     | +2 seconds     | 1s
   2       | Connection Error     | +4 seconds     | 7s
   3       | Connection Error     | +8 seconds     | 15s
   4       | Connection Error     | +16 seconds    | 31s
   5       | Connection Error     | +32 seconds    | 63s
   6+      | —                    | —              | DEAD-LETTERED AT 5

   
Key Formula: delay = 2^(attemptNumber)
   Attempt 1: 2^1 = 2 seconds
   Attempt 2: 2^2 = 4 seconds
   Attempt 3: 2^3 = 8 seconds
   Attempt 4: 2^4 = 16 seconds
   Attempt 5: 2^5 = 32 seconds
   Attempt 6+: Capped at 60 seconds (but won't reach here, dead-lettered at 5)
```

---

## Database State Diagram

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                        OUTBOX MESSAGE LIFECYCLE                             │
└─────────────────────────────────────────────────────────────────────────────┘

                               NEW MESSAGE
                                   │
                                   ▼
                        ┌──────────────────┐
                        │  PENDING STATE   │
                        │                  │
                        │ attempt_count=0  │
                        │ next_attempt=NULL│
                        │ processed_at=NULL│
                        └────────┬─────────┘
                                 │
                    ┌────────────┴────────────┐
                    │                         │
                    ▼                         ▼
            (API Running)            (API Offline)
                 │                         │
                 ▼                         ▼
        ┌──────────────────┐    ┌──────────────────┐
        │ PROCESS SUCCESS  │    │  ATTEMPT 1 FAIL  │
        │                  │    │                  │
        │ processed_at=NOW │    │ attempt_count=1  │
        │ next_attempt=NULL│    │ next_attempt=   │
        │ last_error=NULL  │    │   NOW + 2s       │
        └──────────────────┘    └────────┬─────────┘
                                         │
                                 ┌───────┴────────┐
                                 │                │
                        ┌────────▼────────┐       │
                        │ BACKOFF WINDOW  │       │
                        │                 │       │
                        │ (Wait 2 seconds)│       │
                        │                 │       │
                        └────────┬────────┘       │
                                 │                │
                        (Timer expires)   (API still down)
                                 │                │
                                 └───────┬────────┘
                                         ▼
                        ┌──────────────────────────┐
                        │  ATTEMPT 2 FAIL          │
                        │                          │
                        │ attempt_count=2          │
                        │ next_attempt=NOW + 4s    │
                        └────────┬─────────────────┘
                                 │
                                 ▼
                        ┌──────────────────┐
                        │ BACKOFF WINDOW   │
                        │ (Wait 4 seconds) │
                        └────────┬─────────┘
                                 │
                        (Timer expires)
                                 │
                                 ▼
                        ┌──────────────────┐
                        │  ATTEMPT 3 FAIL  │
                        │ attempt_count=3  │
                        │ next_attempt=    │
                        │   NOW + 8s       │
                        └────────┬─────────┘
                                 │
                        [Pattern repeats for attempts 4 and 5]
                                 │
                                 ▼
                        ┌──────────────────────────┐
                        │  ATTEMPT 5 FAIL          │
                        │  (MAX ATTEMPTS REACHED)  │
                        │                          │
                        │ attempt_count=5          │
                        │ dead_lettered_at=NOW     │
                        │ next_attempt=NULL        │
                        └────────┬─────────────────┘
                                 │
                                 ▼
                        ┌──────────────────────────┐
                        │  DEAD-LETTERED STATE     │
                        │  (Quarantined)           │
                        │                          │
                        │ Skipped by worker polls  │
                        │ Requires manual recovery │
                        └──────────────────────────┘

                            (If API Restarts:)
            ┌───────────────────────────────────────────────┐
            │  Non-dead-lettered messages with pending      │
            │  retries check if next_attempt_at <= now()    │
            │  If true, worker attempts broadcast again     │
            └───────────────────────────────────────────────┘
                                 │
                                 ▼
                        ┌──────────────────┐
                        │ PROCESS SUCCESS  │
                        │ (Auto-recovered) │
                        │                  │
                        │ processed_at=NOW │
                        │ next_attempt=NULL│
                        │ last_error=NULL  │
                        └──────────────────┘
```

---

## SQL Query Decision Tree

```
To understand a message's current state, use this decision tree:

START: Run query to get outbox_messages row
│
├─► processed_at_utc IS NOT NULL
│   └─► ✅ SUCCESSFULLY PROCESSED
│       └─► Message was broadcast and cleared
│
├─► processed_at_utc IS NULL
│   │
│   ├─► dead_lettered_at_utc IS NOT NULL
│   │   └─► ⚠️  DEAD-LETTERED (QUARANTINED)
│   │       └─► Message reached 5 attempts, now skipped by worker
│   │       └─► Requires manual recovery
│   │
│   └─► dead_lettered_at_utc IS NULL
│       │
│       ├─► attempt_count = 0
│       │   └─► ⏳ PENDING (not yet attempted)
│       │
│       ├─► attempt_count > 0 AND next_attempt_at_utc IS NULL
│       │   └─► 🔄 READY FOR IMMEDIATE RETRY
│       │       └─► No backoff scheduled; worker will pick up next poll
│       │
│       ├─► attempt_count > 0 AND next_attempt_at_utc <= NOW(UTC)
│       │   └─► 🔄 ELIGIBLE FOR RETRY NOW
│       │       └─► Worker should pick this up in next poll cycle
│       │
│       └─► attempt_count > 0 AND next_attempt_at_utc > NOW(UTC)
│           └─► ⏸️  IN BACKOFF WINDOW
│               └─► Message will be skipped until timer expires
│               └─► Time remaining = next_attempt_at - NOW(UTC)
```

---

## Expected vs. Actual Outputs

### ✅ Expected: Immediate After 1st Failure

```
 id              | attempt_count | next_attempt_at_utc | last_error
─────────────────┼───────────────┼─────────────────────┼──────────────────────
 xxxxxxxx-...    |             1 | 2026-11-24T10:19:23Z| Unable to connect...
```

### ✅ Expected: During Backoff Window (1-2 seconds later)

```
 id              | attempt_count | next_attempt_at_utc | status
─────────────────┼───────────────┼─────────────────────┼─────────────────
 xxxxxxxx-...    |             1 | 2026-11-24T10:19:23Z| BACKOFF ACTIVE
                                                        (time remaining: ~1s)
```

### ✅ Expected: After 2nd Failure (after backoff expires)

```
 id              | attempt_count | next_attempt_at_utc | last_error
─────────────────┼───────────────┼─────────────────────┼──────────────────────
 xxxxxxxx-...    |             2 | 2026-11-24T10:19:27Z| Unable to connect...
                                        (note: 4 seconds further out than before)
```

### ✅ Expected: After Max Attempts & Dead-Lettering

```
 id              | attempt_count | next_attempt_at_utc | dead_lettered_at_utc
─────────────────┼───────────────┼─────────────────────┼─────────────────────
 xxxxxxxx-...    |             5 | NULL                | 2026-11-24T10:19:51Z
                                (no future retry)      (quarantine timestamp)
```

### ✅ Expected: After Recovery (API Restarted & Broadcast Succeeded)

```
 id              | processed_at_utc | next_attempt_at_utc | last_error
─────────────────┼──────────────────┼─────────────────────┼────────────
 xxxxxxxx-...    | 2026-11-24T10:20Z| NULL                | NULL
                 (success timestamp)(no retry needed)     (error cleared)
```

---

## Worker Log Pattern Matching

### Expected Log Sequence

```
[2026-11-24T10:19:21.000Z] [info] OutboxProcessorWorker starting...

[2026-11-24T10:19:21.100Z] [info] Processing outbox batch...

[2026-11-24T10:19:22.000Z] [warn] Connection error while broadcasting message xxxxxxxx-...aaaa 
                                  (attempt 1/5); will retry.
                                  
[2026-11-24T10:19:22.050Z] [warn] Outbox message xxxxxxxx-...aaaa encountered connection error; 
                                  backing off until 2026-11-24T10:19:24Z.

[2026-11-24T10:19:22.100Z] [info] Processing outbox batch... (but message is skipped due to backoff)

[2026-11-24T10:19:23.100Z] [info] Processing outbox batch... (message still skipped)

[2026-11-24T10:19:24.100Z] [warn] Connection error while broadcasting message xxxxxxxx-...aaaa 
                                  (attempt 2/5); will retry.
                                  
[2026-11-24T10:19:24.150Z] [warn] Outbox message xxxxxxxx-...aaaa failed; backing off until 
                                  2026-11-24T10:19:28Z.

...

[2026-11-24T10:19:51.100Z] [error] Outbox message xxxxxxxx-...aaaa (TestEvent) reached max 
                                   attempts (5) and was dead-lettered.

...

[2026-11-24T10:19:55.100Z] [info] API health check: OK (after restart)

[2026-11-24T10:20:00.100Z] [info] Outbox message xxxxxxxx-...aaaa (TestEvent) processed 
                                  successfully.
```

---

## Troubleshooting Flow Chart

```
Problem: Backoff not working
│
├─► Check: Is the API actually stopped?
│   ├─► Yes → Continue debugging
│   └─► No → Stop the API first!
│
├─► Check: Is the worker running?
│   ├─► Yes → Continue debugging
│   └─► No → Start the worker!
│
├─► Check: Does the worker log show "Connection error"?
│   ├─► Yes → Continue debugging
│   └─► No → Verify message was sent; check API logs
│
├─► Check: Is next_attempt_at_utc being set?
│   ├─► Yes → Continue debugging
│   └─► No → Check OutboxBackoffPolicy.ComputeDelay()
│
├─► Check: Is backoff time increasing?
│   ├─► Yes → ✅ Backoff is working!
│   └─► No → Check backoff formula
│
└─► Check: Is message being skipped during backoff window?
    ├─► Yes → ✅ Message lifecycle is correct!
    └─► No → Check worker polling query filters
```

---

## Performance Expectations

### Polling Frequency
- Default: Every 1000ms (1 second)
- Expected poll cycles per minute: ~60
- Expected poll cycles for 5 attempts with backoff: ~63 seconds (2+4+8+16+32+1=63s)

### Batch Processing
- Default batch size: 50 messages
- If 100+ messages fail, they're processed in 2 batches (50 + 50)
- Each batch is processed independently

### Database Load
- Polling query: 1 SELECT per second (filtered by indexes)
- Update queries: 1-5 per message, only on failure/success
- Expected queries for 1 message through 5 attempts: ~10-15 total

---

## Success Checklist Visualized

```
[ ] STEP 1: Baseline (all services running)
    └─► Message shows processed_at ≠ NULL (or pending with attempt_count=0)

[ ] STEP 2: Stop API
    └─► Aspire shows api as "Stopped"

[ ] STEP 3: Observe 1st Failure
    └─► attempt_count = 1
    └─► next_attempt_at = now + 2s
    └─► last_error ≠ NULL

[ ] STEP 4: Confirm Backoff Window
    └─► attempt_count stays at 1
    └─► next_attempt_at unchanged
    └─► Worker logs show "skipping" (via absence of attempt 2 logs)

[ ] STEP 5: Wait for Timer
    └─► next_attempt_at <= now()
    └─► Worker logs show attempt 2

[ ] STEP 6: Observe 2nd Failure & Backoff
    └─► attempt_count = 2
    └─► next_attempt_at = now + 4s (doubled)

[ ] STEP 7: (Optional) Continue Through Attempts 3-5
    └─► 3: attempt_count=3, next_attempt=now+8s
    └─► 4: attempt_count=4, next_attempt=now+16s
    └─► 5: attempt_count=5, next_attempt=now+32s OR dead-lettered

[ ] STEP 8: Confirm Dead-Lettering
    └─► attempt_count = 5
    └─► dead_lettered_at ≠ NULL
    └─► next_attempt_at = NULL

[ ] STEP 9: Restart API
    └─► Aspire shows api as "Running"

[ ] STEP 10: Confirm Recovery
    └─► processed_at ≠ NULL (or still pending if max attempts reached)
    └─► last_error = NULL
    └─► next_attempt_at = NULL

════════════════════════════════════════════════════════════════════════════════
✅ ALL CHECKED? The outbox backoff mechanism is working correctly!
════════════════════════════════════════════════════════════════════════════════
```

---

## Connection to Code

```
OutboxBackoffPolicy.cs
  │
  └─► ComputeDelay(attemptCount: int) → TimeSpan
      ├─► Attempts: 1,2,3,4,5,6+
      └─► Delays:   2s,4s,8s,16s,32s,60s

OutboxProcessorWorker.cs
  │
  ├─► ExecuteAsync() — Main polling loop
  │   └─► Runs every PollIntervalMilliseconds
  │
  ├─► ProcessBatchAsync() — Batch processing
  │   │
  │   ├─► Query: Fetch unprocessed, non-dead-lettered, eligible messages
  │   │   └─► Filter: attempt_count < 5 AND (next_attempt IS NULL OR next_attempt <= now)
  │   │
  │   └─► For each message:
  │       ├─► (On Connection Error)
  │       │   ├─► Increment attempt_count
  │       │   ├─► Set next_attempt = now + ComputeDelay(newAttempt)
  │       │   └─► Save last_error
  │       │
  │       ├─► (On Max Attempts = 5)
  │       │   ├─► Set dead_lettered_at = now
  │       │   ├─► Clear next_attempt
  │       │   └─► Skip all future polling
  │       │
  │       └─► (On Success)
  │           ├─► Set processed_at = now
  │           ├─► Clear next_attempt
  │           └─► Clear last_error
```

---

**For detailed verification steps**, see: [OUTBOX_BACKOFF_VERIFICATION_STEPS.md](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)

**For quick checklist**, see: [OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)

**For SQL utilities**, see: [OUTBOX_BACKOFF_TESTING_UTILITIES.md](./OUTBOX_BACKOFF_TESTING_UTILITIES.md)
