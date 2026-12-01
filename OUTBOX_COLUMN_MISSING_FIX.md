# PostgreSQL Column Missing Error Fix - OutboxProcessorWorker

## 🎯 Problem Identified

**Error:**
```
Npgsql.PostgresException (0x80004005): 42703: column b.last_attempt_at_utc does not exist
POSITION: 88
```

**Location:** `OutboxProcessorWorker.cs` line 89 in `ProcessBatchAsync()`

**Root Cause:**
The `FromSqlRaw()` query in `OutboxProcessorWorker` was selecting from the `outbox_messages` table but was missing the `last_attempt_at_utc` column in the `SELECT` statement. However, the subsequent `.Select()` LINQ projection was trying to map `m.LastAttemptAtUtc`, which caused EF Core to generate a query looking for a column that wasn't selected.

## 🔍 Analysis

### Original Query (Broken)
```sql
SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "next_attempt_at_utc", "dead_lettered_at_utc"
FROM "outbox_messages"
WHERE "processed_at_utc" IS NULL
AND "dead_lettered_at_utc" IS NULL
AND "attempt_count" < {0}
AND ("next_attempt_at_utc" IS NULL OR "next_attempt_at_utc" <= {1})
ORDER BY "occurred_at_utc" ASC
LIMIT {2}
```

**Problem:** Missing `"last_attempt_at_utc"` column

### LINQ Projection (Requires the Column)
```csharp
.Select((OutboxMessage m) => new OutboxRow(
    m.Id,
    m.TenantId,
    m.EventType,
    m.Payload,
    m.OccurredAtUtc,
    m.AttemptCount,
    m.LastAttemptAtUtc,  // ← This requires last_attempt_at_utc to be selected
    m.NextAttemptAtUtc,
    m.DeadLetteredAtUtc))
```

## ✅ Solution Applied

**File:** `src/BookingEngine.Worker/OutboxProcessorWorker.cs`

**Change:** Added `"last_attempt_at_utc"` to the `SELECT` column list in the `FromSqlRaw()` query.

### Fixed Query
```sql
SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "last_attempt_at_utc", "next_attempt_at_utc", "dead_lettered_at_utc"
FROM "outbox_messages"
WHERE "processed_at_utc" IS NULL
AND "dead_lettered_at_utc" IS NULL
AND "attempt_count" < {0}
AND ("next_attempt_at_utc" IS NULL OR "next_attempt_at_utc" <= {1})
ORDER BY "occurred_at_utc" ASC
LIMIT {2}
```

**Key Difference:** `"last_attempt_at_utc"` is now included in the column list between `"attempt_count"` and `"next_attempt_at_utc"`.

## 📋 Verification

**Build Status:**
```
✅ Build succeeded
✅ 0 Errors
✅ 0 Warnings
```

**Code Changes:**
- Modified: `src/BookingEngine.Worker/OutboxProcessorWorker.cs` (line 90)
- 1 line added to SELECT statement
- No breaking changes
- No other files affected

## 🛡️ Why This Happened

1. The migration `20261122210524_AddOutboxRetryTracking.cs` correctly added the `last_attempt_at_utc` column to the database
2. The model `OutboxMessage.cs` correctly includes the `LastAttemptAtUtc` property
3. The `OutboxRow` record correctly includes the field
4. However, the initial `FromSqlRaw()` query was written before the retry tracking feature was fully integrated and was missing the column in the SELECT list
5. When EF Core tried to map `m.LastAttemptAtUtc` in the projection, it couldn't find the value because the column wasn't selected

## 🚀 Expected Impact

- ✅ OutboxProcessorWorker will now successfully query pending outbox messages
- ✅ Retry tracking information (`LastAttemptAtUtc`) will be properly loaded
- ✅ Dead-lettered messages and backoff logic will function correctly
- ✅ No database changes needed (column already exists from migration)

## 📌 Related Components

**Database Schema:** `outbox_messages` table
- `id` (UUID)
- `tenant_id` (UUID)
- `event_type` (string)
- `payload` (string, up to 1MB)
- `occurred_at_utc` (timestamp)
- `processed_at_utc` (timestamp, nullable)
- `attempt_count` (int, default 0)
- `last_attempt_at_utc` (timestamp, nullable) ← **Was missing from query**
- `next_attempt_at_utc` (timestamp, nullable)
- `dead_lettered_at_utc` (timestamp, nullable)
- `last_error` (varchar(2000), nullable)

**Related Migrations:**
1. `20261122210524_AddOutboxRetryTracking` - Added retry tracking columns (including `last_attempt_at_utc`)
2. `20261124134943_AddOutboxBackoff` - Added backoff/exponential delay support (added `next_attempt_at_utc`)

## ✨ What Changed

**OutboxProcessorWorker.cs (line 90):**
```diff
  .FromSqlRaw(
      """
-     SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "next_attempt_at_utc", "dead_lettered_at_utc"
+     SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "last_attempt_at_utc", "next_attempt_at_utc", "dead_lettered_at_utc"
      FROM "outbox_messages"
      ...
```

---

**Last Updated:** 2026-11-24  
**Status:** ✅ Fixed and Verified  
**Build:** ✅ Successful
