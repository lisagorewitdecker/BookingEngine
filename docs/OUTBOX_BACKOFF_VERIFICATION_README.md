# Outbox Backoff Verification: Complete Reference

## 📋 Document Overview

This directory contains **comprehensive documentation and utilities** for verifying and testing the **outbox backoff and retry mechanism** in BookingEngine.

### 📂 Key Documents

| Document | Purpose | Best For |
|----------|---------|----------|
| **[OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)** | Quick step-by-step checklist | Running through the verification **quickly** |
| **[OUTBOX_BACKOFF_VERIFICATION_STEPS.md](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)** | Detailed verification guide | **Deep understanding** of each step and expected results |
| **[OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)** | Pre-written SQL queries | **Copy-paste ready** queries for every verification stage |
| **[OUTBOX_BACKOFF_TESTING_UTILITIES.md](./OUTBOX_BACKOFF_TESTING_UTILITIES.md)** | Utilities, test data, monitoring | **Helper functions**, test data templates, performance checks |

---

## 🎯 Quick Start

### For the Impatient ⚡
1. Open **[OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)**
2. Follow the **checkbox items** in order
3. Use queries from **[OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)** as instructed
4. Done! ✅

### For the Thorough 📚
1. Read **[OUTBOX_BACKOFF_VERIFICATION_STEPS.md](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)** for full context
2. Each step explains **why** things work the way they do
3. Use specific queries from the SQL script as referenced
4. Refer to **[OUTBOX_BACKOFF_TESTING_UTILITIES.md](./OUTBOX_BACKOFF_TESTING_UTILITIES.md)** for advanced monitoring
5. Understand the complete flow ✅

---

## 🔄 The Verification Flow (High-Level)

```
Step 1: Baseline (all services healthy)
        ↓
Step 2: Stop the API (trigger failures)
        ↓
Step 3: Observe first retry attempt + backoff assignment (attempt_count=1, next_at ≈ now+2s)
        ↓
Step 4: Confirm backoff window (message NOT retried during backoff)
        ↓
Step 5: Wait for backoff to expire
        ↓
Step 6: Observe second retry + doubled backoff (attempt_count=2, next_at ≈ now+4s)
        ↓
Step 7: (Optional) Continue through attempts 3, 4, 5
        ↓
Step 8: Confirm dead-lettering at max attempts (attempt_count=5, dead_lettered_at ≠ NULL)
        ↓
Step 9: Restart the API
        ↓
Step 10: Confirm auto-recovery (processed_at ≠ NULL, no future retries)
```

**Expected Timeline:**
- Attempt 1 → fail → wait 2s
- Attempt 2 → fail → wait 4s
- Attempt 3 → fail → wait 8s
- Attempt 4 → fail → wait 16s
- Attempt 5 → fail → dead-lettered (no retry)

---

## 🚀 Implementation Details

### Backoff Algorithm

Defined in: [`src/BookingEngine.Worker/OutboxBackoffPolicy.cs`](../src/BookingEngine.Worker/OutboxBackoffPolicy.cs)

```csharp
public static TimeSpan ComputeDelay(int attemptCount)
{
    var exponent = Math.Clamp(attemptCount - 1, 0, 5);
    var seconds = Math.Min(60, Math.Pow(2, exponent + 1));
    return TimeSpan.FromSeconds(seconds);
}
```

**Backoff Progression:**
- Attempt 1: 2^(1) = 2 seconds
- Attempt 2: 2^(2) = 4 seconds
- Attempt 3: 2^(3) = 8 seconds
- Attempt 4: 2^(4) = 16 seconds
- Attempt 5: 2^(5) = 32 seconds
- Attempt 6+: Capped at 60 seconds

### Worker Logic

Defined in: [`src/BookingEngine.Worker/OutboxProcessorWorker.cs`](../src/BookingEngine.Worker/OutboxProcessorWorker.cs)

**Key Behaviors:**

1. **Polling Query** (every 1 second):
   - Fetches unprocessed, non-dead-lettered messages
   - Only if `attempt_count < 5` and `next_attempt_at_utc <= now()`
   - Limits to batch size (default: 50)

2. **On Connection Error**:
   - Increment `attempt_count`
   - Set `last_attempt_at_utc = now()`
   - Set `next_attempt_at_utc = now() + ComputeDelay(newAttemptCount)`
   - Save `last_error` message
   - Log warning with backoff timestamp

3. **On Max Attempts Reached (attempt_count = 5)**:
   - Set `dead_lettered_at_utc = now()` (quarantine)
   - Clear `next_attempt_at_utc` (no retry scheduled)
   - Log error message
   - Message is now **skipped** by polling query

4. **On Success**:
   - Set `processed_at_utc = now()`
   - Clear `next_attempt_at_utc` and `last_error`
   - Log info message

### Database Schema

Migration: [`src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs`](../src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs)

**Columns Added:**
- `attempt_count INT DEFAULT 0` — Number of failed attempts
- `last_attempt_at_utc TIMESTAMP WITH TIME ZONE` — When the last attempt occurred
- `next_attempt_at_utc TIMESTAMP WITH TIME ZONE` — When the next retry should occur
- `dead_lettered_at_utc TIMESTAMP WITH TIME ZONE` — When the message was quarantined (NULL if still retrying)
- `last_error VARCHAR(2000)` — Error message from the last attempt

**All timestamps are stored and compared in UTC.**

---

## 🔍 Key Verification Points

### ✅ Backoff Increments Correctly
- Each failed attempt results in `next_attempt_at_utc` being pushed further out
- Backoff follows the formula: 2^(attempt + 1) seconds, capped at 60 seconds
- During backoff window, message is NOT retried (skipped by polling query)

### ✅ Attempt Counter Increments
- Each failed connection attempt increments `attempt_count` by 1
- Counter only increments when `now() >= next_attempt_at_utc`
- Stays stable while in backoff window

### ✅ Dead-Lettering Works
- After 5 failed attempts, message is quarantined with `dead_lettered_at_utc IS NOT NULL`
- Dead-lettered messages are never retried by the worker
- `next_attempt_at_utc` is cleared (set to NULL)
- Requires manual intervention to recover

### ✅ Recovery After API Restart
- When API comes back online, non-dead-lettered messages are retried
- Worker marks them as `processed_at_utc IS NOT NULL` on success
- `last_error` is cleared
- `next_attempt_at_utc` is cleared
- Dead-lettered messages remain untouched

---

## ⚠️ Important Notes

### Timezone Handling
- **ALL timestamps in `outbox_messages` are stored in UTC**
- When querying, **always compare with `now() AT TIME ZONE 'utc'`** to avoid timezone confusion
- Example:
  ```sql
  -- CORRECT:
  WHERE next_attempt_at_utc <= (now() AT TIME ZONE 'utc')
  
  -- WRONG (timezone offset will cause issues):
  WHERE next_attempt_at_utc <= now()
  ```

### Backoff During Testing
If you want to speed up testing (optional):
1. Temporarily reduce backoff multiplier in `OutboxBackoffPolicy.cs`
   ```csharp
   var seconds = Math.Min(10, Math.Pow(2, exponent));  // Smaller values: 1s, 2s, 4s, 8s, 16s instead of 2s, 4s, 8s, 16s, 32s
   ```
2. Adjust worker poll interval in configuration
   ```json
   "OutboxWorker": { "PollIntervalMilliseconds": 500 }
   ```
3. **Revert these changes after testing!**

### Dead-Lettered Messages
- Completely skipped by worker polling query
- No automatic recovery—requires manual database update
- Use this query to recover (if needed):
  ```sql
  UPDATE outbox_messages
  SET dead_lettered_at_utc = NULL, next_attempt_at_utc = (now() AT TIME ZONE 'utc'), last_error = NULL
  WHERE id = 'message-id'::uuid;
  ```

---

## 🧪 Testing Scenarios

### Scenario 1: Basic Backoff (Recommended for Quick Verification)
1. Start with all services running
2. Create one test message
3. Stop API
4. Observe: attempt_count increments, backoff assigned
5. Wait for backoff to expire
6. Observe: attempt_count increments again, backoff doubled
7. Restart API
8. Observe: message recovers

**Time:** ~10 seconds (can be faster with reduced backoff)

### Scenario 2: Full 5-Attempt Cycle (Deep Testing)
1. Create one test message
2. Stop API
3. Observe and confirm each of 5 attempts with backoff progression
4. Confirm dead-lettering after 5th attempt
5. Restart API
6. Confirm dead-lettered message remains untouched

**Time:** ~2-3 minutes (using default backoff)

### Scenario 3: Batch Processing (Load Testing)
1. Create 10+ test messages
2. Stop API
3. Monitor worker batching (default: 50 messages per batch)
4. Watch attempt counts and backoff timestamps progress
5. Restart API
6. Confirm batch recovery

**Time:** ~5-10 minutes (depending on batch size)

---

## 📊 Monitoring & Observability

### Worker Logs
Search for these patterns to track backoff behavior:

```bash
# First attempt failure
grep "Connection error.*attempt 1/5" worker.log

# Backoff assignment
grep "backing off until" worker.log

# Max attempts / dead-lettering
grep "reached max attempts" worker.log

# Successful recovery
grep "processed successfully" worker.log
```

### Database Queries
Use the **[OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)** queries to:
- Track a specific message's retry journey
- Monitor current status of all pending messages
- Identify stuck messages
- Verify backoff progression

### Live Monitoring
From **[OUTBOX_BACKOFF_TESTING_UTILITIES.md](./OUTBOX_BACKOFF_TESTING_UTILITIES.md)**:
```bash
# Refresh every 5 seconds (Linux/Mac)
watch -n 5 "psql bookingdb -c 'SELECT...'"
```

---

## 🛠️ Troubleshooting

| Problem | Likely Cause | Solution |
|---------|---|---|
| Backoff not increasing | `ComputeDelay()` logic broken | Check formula in `OutboxBackoffPolicy.cs` |
| Worker not retrying | `PollIntervalMilliseconds` very high | Lower poll interval or wait longer |
| Timestamps confused | Timezone offset | Always use `now() AT TIME ZONE 'utc'` |
| Message never failed | API still running | Confirm connection failure in logs |
| Dead-lettered message won't retry | Expected behavior | Requires manual flag clearing |

---

## 📚 Related Code

- **Worker**: [`src/BookingEngine.Worker/OutboxProcessorWorker.cs`](../src/BookingEngine.Worker/OutboxProcessorWorker.cs)
- **Backoff Policy**: [`src/BookingEngine.Worker/OutboxBackoffPolicy.cs`](../src/BookingEngine.Worker/OutboxBackoffPolicy.cs)
- **Migration**: [`src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs`](../src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs)
- **Unit Tests**: [`tests/BookingEngine.UnitTests/OutboxBackoffPolicyTests.cs`](../tests/BookingEngine.UnitTests/OutboxBackoffPolicyTests.cs)
- **Integration Tests**: [`tests/BookingEngine.UnitTests/OutboxBackoffIntegrationTests.cs`](../tests/BookingEngine.UnitTests/OutboxBackoffIntegrationTests.cs)
- **Dead-Letter Tests**: [`tests/BookingEngine.UnitTests/OutboxProcessorWorkerDeadLetterTests.cs`](../tests/BookingEngine.UnitTests/OutboxProcessorWorkerDeadLetterTests.cs)

---

## ✅ Success Criteria

After completing verification, confirm:

1. ✅ Backoff increments exponentially (2s, 4s, 8s, 16s, 32s)
2. ✅ Attempt counter stays stable during backoff window
3. ✅ Attempt counter increments when timer expires
4. ✅ Dead-lettering occurs after 5 attempts
5. ✅ Dead-lettered messages are never retried
6. ✅ Messages auto-recover when API comes back online
7. ✅ Worker logs show appropriate warnings and errors
8. ✅ Database timestamps are consistent (UTC)

**If all 8 criteria are met, the outbox backoff mechanism is working correctly!** 🎉

---

## 🚀 Next Steps

1. **Choose your testing approach:**
   - Quick: Use [OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)
   - Deep: Use [OUTBOX_BACKOFF_VERIFICATION_STEPS.md](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)

2. **Gather your tools:**
   - SQL query tool (psql, pgAdmin, IDE)
   - Aspire Dashboard
   - Text editor for worker logs

3. **Start testing:**
   - Follow the step-by-step guide
   - Use provided SQL queries
   - Monitor worker logs and database state

4. **Document results:**
   - Record backoff times for each attempt
   - Note any deviations from expected behavior
   - Save query outputs for reference

---

## 📞 Questions?

Refer to:
- **Implementation Details**: [OUTBOX_BACKOFF_VERIFICATION_STEPS.md](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md) → "Implementation" section
- **SQL Troubleshooting**: [OUTBOX_BACKOFF_TESTING_UTILITIES.md](./OUTBOX_BACKOFF_TESTING_UTILITIES.md) → "Troubleshooting Quick Links"
- **Source Code**: Files linked above in "Related Code" section

---

**Last Updated:** 2026-11-24  
**Status:** ✅ Verification Documentation Complete

For detailed implementation, see the related source files and migration in the repository.
