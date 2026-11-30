# Outbox Backoff Verification Checklist

## Pre-Flight Checklist

- [ ] Aspire Dashboard is open and accessible
- [ ] `postgres` (bookingdb) shows as **Running**
- [ ] `worker` (BookingEngine.Worker.csproj) shows as **Running**
- [ ] `api` (BookingEngine.Api.csproj) shows as **Running**
- [ ] Database connectivity verified (can query `outbox_messages` table)
- [ ] At least one pending or new outbox message exists
- [ ] SQL query tool (psql, pgAdmin, IDE) is ready

---

## Step-by-Step Verification

### ✅ STEP 1: Baseline (All Services Running)

**What to do:**
- Run the **BASELINE** query from `OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`
- Verify all messages show `processed_at_utc IS NOT NULL` (successfully processed) OR `attempt_count = 0` (pending)

**Expected:**
- No messages in failed state if API is healthy
- `last_error IS NULL` and `next_attempt_at_utc IS NULL` for healthy messages

---

### ✅ STEP 2: Stop the API

**What to do:**
1. Open Aspire Dashboard
2. Right-click on **api** resource → **Stop** (or Force Stop)
3. Confirm in Aspire that `api` shows **Stopped/Finished**
4. **Keep `postgres` and `worker` running!**

**Expected:**
- Aspire shows api as stopped
- Worker logs show connection/HTTP errors

---

### ✅ STEP 3: Immediate Failure State (First Attempt)

**What to do:**
- Run the **IMMEDIATE POST-FAILURE** query within 5 seconds of stopping API
- Observe failed messages

**Expected Results:**
- ✅ `attempt_count = 1`
- ✅ `last_error` contains connection error message
- ✅ `next_attempt_at_utc` is ~2 seconds in the future
- ✅ `processed_at_utc IS NULL`
- ✅ `dead_lettered_at_utc IS NULL`
- ✅ `time_until_next_retry` shows ~2 seconds remaining

**Example Output:**
```
 id              | attempt_count | next_attempt_at_utc | time_until_next_retry
 xxxxxxxx-...    |             1 | 2026-11-24T10:19:23Z| 00:00:02
```

✅ **PASS** if results match expected

---

### ✅ STEP 4: Backoff Window Stability (Before Timer Expires)

**What to do:**
- Wait 1 second
- Run the **BACKOFF WINDOW** query again
- Verify message is NOT being retried

**Expected Results:**
- ✅ `attempt_count` stays at 1 (no new attempt)
- ✅ `last_attempt_at_utc` unchanged
- ✅ `next_attempt_at_utc` unchanged
- ✅ `time_until_retry` smaller (now ~1 second)
- ✅ `retry_status = 'BACKOFF ACTIVE'`

**Key:** Message is still in backoff window; worker skips it.

✅ **PASS** if `attempt_count` and timestamps are stable

---

### ✅ STEP 5: Wait for Backoff to Expire

**What to do:**
- Note the `next_attempt_at_utc` timestamp
- Wait until `now() >= next_attempt_at_utc` (should be ~2 seconds total)
- Watch worker logs for second attempt warning

**Expected:**
- Worker logs show: `[warn] Connection error while broadcasting message {MessageId} (attempt 2/5)...`
- Worker logs show: `[warn] Outbox message {MessageId} failed; backing off until {NextAttemptAtUtc}...`

---

### ✅ STEP 6: Second Attempt & Backoff Progression

**What to do:**
- After observing second attempt in logs, run **SECOND RETRY ATTEMPT** query
- Verify backoff doubled

**Expected Results:**
- ✅ `attempt_count = 2` (incremented)
- ✅ `last_attempt_at_utc` updated to new attempt time
- ✅ `next_attempt_at_utc` is now ~4 seconds further out (2x the first backoff)
- ✅ `last_error` updated

**Backoff Progression:**
```
Attempt 1: fail → wait 2 seconds
Attempt 2: fail → wait 4 seconds ← You are here
Attempt 3: fail → wait 8 seconds
Attempt 4: fail → wait 16 seconds
Attempt 5: fail → wait 32 seconds OR dead-lettered
```

✅ **PASS** if backoff doubled (2s → 4s)

---

### ✅ STEP 7: (Optional) Continue Through All 5 Attempts

**What to do:**
- Optionally repeat steps 5-6 for attempts 3, 4, and 5
- Or use temporary config changes to speed up backoff for testing
- Watch for dead-lettering trigger

**Expected:**
- Attempt 3: backoff = 8s
- Attempt 4: backoff = 16s
- Attempt 5: backoff = 32s, then dead-lettered after failure

---

### ✅ STEP 8: Confirm Dead-Lettering

**What to do:**
- Run the **MAX ATTEMPTS & DEAD-LETTERING** query
- Find messages with `dead_lettered_at_utc IS NOT NULL`

**Expected Results:**
- ✅ `attempt_count = 5` (reached max)
- ✅ `dead_lettered_at_utc IS NOT NULL` (quarantined)
- ✅ `next_attempt_at_utc IS NULL` (no retry scheduled)
- ✅ Worker logs show: `[error] Outbox message {OutboxId} ({EventType}) reached max attempts (5) and was dead-lettered.`

✅ **PASS** if message is quarantined

---

### ✅ STEP 9: Restart the API

**What to do:**
1. Open Aspire Dashboard
2. Right-click on **api** resource → **Start**
3. Wait for api to show **Running**
4. Verify API is accepting requests (curl health endpoint)

**Expected:**
- Aspire shows api as **Running**
- No connection errors in logs

---

### ✅ STEP 10: Confirm Recovery & Auto-Retry

**What to do:**
- For non-dead-lettered messages with `next_attempt_at_utc <= now()`:
  - Wait for worker to pick up message
  - Run **RECOVERY** query to verify successful broadcast
- For dead-lettered messages:
  - Confirm they remain quarantined (no auto-retry)

**Expected Results (Successfully Recovered):**
- ✅ `processed_at_utc IS NOT NULL` (broadcast succeeded)
- ✅ `dead_lettered_at_utc IS NULL` (not quarantined)
- ✅ `last_error IS NULL` (error cleared)
- ✅ `next_attempt_at_utc IS NULL` (no retry needed)
- ✅ Worker logs show: `[info] Outbox message {MessageId} ({EventType}) processed successfully.`

**Expected Results (Dead-Lettered Remain Quarantined):**
- ✅ `dead_lettered_at_utc IS NOT NULL` (unchanged)
- ✅ `processed_at_utc IS NULL` (never recovered)
- ✅ No worker log entry for this message (skipped due to dead-letter)

✅ **PASS** if recovery succeeded

---

## Summary Table

| Step | Action | Expected State | Query |
|------|--------|---|---|
| 1 | All services running | No failed messages | BASELINE |
| 2 | Stop API | — | (Aspire) |
| 3 | Observe 1st failure | `attempt=1`, `next_at=now+2s` | IMMEDIATE POST-FAILURE |
| 4 | Wait in backoff | `attempt=1` unchanged | BACKOFF WINDOW |
| 5 | Wait for timer | Logs show attempt 2 | (Worker logs) |
| 6 | Observe 2nd failure | `attempt=2`, `next_at=now+4s` | SECOND RETRY ATTEMPT |
| 7 | (Optional) Continue | attempt=3,4,5; backoff=8s,16s,32s | VERIFY BACKOFF PROGRESSION |
| 8 | Confirm max attempts | `attempt=5`, `dead_lettered_at≠NULL` | MAX ATTEMPTS & DEAD-LETTERING |
| 9 | Restart API | API showing Running | (Aspire) |
| 10 | Verify recovery | `processed_at≠NULL`, `next_at=NULL` | RECOVERY |

---

## Quick Failure Resolution

| Issue | Check | Fix |
|---|---|---|
| Message never entered retry state | Is API actually stopped? | `curl http://localhost:5000/health` should fail |
| Timestamps off by hours | Timezone confusion? | Use `now() AT TIME ZONE 'utc'` in queries |
| Backoff not increasing | Backoff logic broken? | Check `OutboxBackoffPolicy.ComputeDelay()` |
| Message didn't recovery after API restart | Is `next_attempt_at_utc <= now()`? | Wait a few more seconds for worker poll |
| Dead-lettered message won't retry | Is `dead_lettered_at_utc` set? | Requires manual intervention to clear |

---

## File References

- **Full Verification Guide**: [`OUTBOX_BACKOFF_VERIFICATION_STEPS.md`](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)
- **SQL Queries**: [`OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)
- **Worker Implementation**: [`src/BookingEngine.Worker/OutboxProcessorWorker.cs`](../src/BookingEngine.Worker/OutboxProcessorWorker.cs)
- **Backoff Policy**: [`src/BookingEngine.Worker/OutboxBackoffPolicy.cs`](../src/BookingEngine.Worker/OutboxBackoffPolicy.cs)
- **Tests**: [`tests/BookingEngine.UnitTests/OutboxBackoffPolicyTests.cs`](../tests/BookingEngine.UnitTests/OutboxBackoffPolicyTests.cs)

---

## Notes for Faster Testing

To speed up manual testing (optional):

1. **Temporarily reduce backoff multiplier** in `OutboxBackoffPolicy.cs`:
   ```csharp
   // Change: Math.Pow(2, exponent + 1)
   // To: Math.Pow(2, exponent) // Halves the delay: 1s, 2s, 4s, 8s, 16s instead of 2s, 4s, 8s, 16s, 32s
   ```

2. **Lower poll interval** in configuration:
   ```json
   "OutboxWorker": {
     "PollIntervalMilliseconds": 500  // Check every 500ms instead of 1s
   }
   ```

3. **Temporarily increase max attempts** to test beyond 5 (optional):
   ```csharp
   // Change: const int maxAttempts = 5;
   // To: const int maxAttempts = 10; // For more testing iterations
   ```

**Remember:** Revert these changes before committing!

---

## Success Criteria

✅ **ALL of the following must be true:**

1. After stopping API: `attempt_count` increments and `next_attempt_at_utc` is set
2. During backoff window: `attempt_count` remains stable; no retry until timer expires
3. After timer expires: `attempt_count` increments again with doubled backoff
4. After 5 failures: Message is dead-lettered with `dead_lettered_at_utc IS NOT NULL`
5. After API restart: Non-dead-lettered messages auto-recover with `processed_at_utc IS NOT NULL`
6. Dead-lettered messages remain quarantined (not auto-recovered)

✅ **If all 6 conditions are met, the outbox backoff mechanism is working correctly!**

---

## Contact / Questions

For detailed explanations of:
- Backoff progression formula → See `OutboxBackoffPolicy.cs`
- Retry logic and dead-lettering → See `OutboxProcessorWorker.cs`
- Database schema → See migration `20261124134943_AddOutboxBackoff.cs`
- Unit test examples → See `OutboxBackoffPolicyTests.cs` and `OutboxBackoffIntegrationTests.cs`
