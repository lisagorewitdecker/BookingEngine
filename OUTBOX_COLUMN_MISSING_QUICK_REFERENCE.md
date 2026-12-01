# Quick Reference: PostgreSQL Column Missing Error

## 🔴 Error
```
Npgsql.PostgresException (0x80004005): 42703: column b.last_attempt_at_utc does not exist
```

## ✅ Fix
**File:** `src/BookingEngine.Worker/OutboxProcessorWorker.cs` (line 90)

**Change:** Add `"last_attempt_at_utc"` to the SELECT statement

```csharp
// Before
SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "next_attempt_at_utc", "dead_lettered_at_utc"

// After
SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "last_attempt_at_utc", "next_attempt_at_utc", "dead_lettered_at_utc"
```

## 🎯 Why
The `.Select()` projection tries to access `m.LastAttemptAtUtc` but the column wasn't in the SELECT list.

## ✨ Status
✅ Fixed and Verified  
✅ Build: 0 Errors, 0 Warnings
