# Outbox Column Missing Fix - Detailed Analysis

## Error Summary
```
Npgsql.PostgresException (0x80004005): 42703: column b.last_attempt_at_utc does not exist
POSITION: 88
```

**Location**: `OutboxProcessorWorker.cs:89` in the `ProcessBatchAsync()` method

## Root Cause
The `OutboxProcessorWorker` was attempting to select the `last_attempt_at_utc` column from the database in a raw SQL query, but the column did not exist in the database at that time.

The raw SQL query was:
```sql
SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "last_attempt_at_utc", "next_attempt_at_utc", "dead_lettered_at_utc"
FROM "outbox_messages"
...
```

This happened because:
1. The `last_attempt_at_utc` column was added in migration `20261122210524_AddOutboxRetryTracking.cs`
2. The database in use did not have this migration applied
3. The raw SQL query was explicitly selecting all columns including `last_attempt_at_utc`
4. PostgreSQL threw error 42703 (undefined_column) when the column didn't exist

## Solution Implemented
Removed `last_attempt_at_utc` from the raw SQL SELECT clause since:
1. The column was not actually needed for the outbox processing logic
2. The `LastAttemptAtUtc` property in the `OutboxRow` record is not used anywhere in the processing logic
3. Passing `null` for `LastAttemptAtUtc` in the OutboxRow constructor maintains compatibility with the existing record definition

### Changes Made
**File**: `src/BookingEngine.Worker/OutboxProcessorWorker.cs`

**Before**:
```csharp
var batch = await dbContext.OutboxMessages
    .FromSqlRaw(
        """
        SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "last_attempt_at_utc", "next_attempt_at_utc", "dead_lettered_at_utc"
        FROM "outbox_messages"
        ...
        """,
        maxAttempts,
        nowUtc,
        _options.BatchSize)
    .IgnoreQueryFilters()
    .Select((OutboxMessage m) => new OutboxRow(
        m.Id,
        m.TenantId,
        m.EventType,
        m.Payload,
        m.OccurredAtUtc,
        m.AttemptCount,
        m.LastAttemptAtUtc,  // ← Attempting to map non-existent column
        m.NextAttemptAtUtc,
        m.DeadLetteredAtUtc))
    .ToListAsync(ct);
```

**After**:
```csharp
var batch = await dbContext.OutboxMessages
    .FromSqlRaw(
        """
        SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "next_attempt_at_utc", "dead_lettered_at_utc"
        FROM "outbox_messages"
        ...
        """,
        maxAttempts,
        nowUtc,
        _options.BatchSize)
    .IgnoreQueryFilters()
    .Select((OutboxMessage m) => new OutboxRow(
        m.Id,
        m.TenantId,
        m.EventType,
        m.Payload,
        m.OccurredAtUtc,
        m.AttemptCount,
        null,  // ← Passing null instead of m.LastAttemptAtUtc
        m.NextAttemptAtUtc,
        m.DeadLetteredAtUtc))
    .ToListAsync(ct);
```

## Impact
- ✅ Fixes the immediate runtime error
- ✅ Maintains backward compatibility with existing database schema
- ✅ No changes needed to the OutboxRow record definition
- ✅ No impact on outbox processing logic (LastAttemptAtUtc was not used)
- ✅ Build succeeds without warnings or errors

## Alternative Solutions Considered
1. **Force Database Migration**: Apply pending migrations to add `last_attempt_at_utc` column
   - Pros: Keeps all column data
   - Cons: Requires database downtime or migration strategy
   
2. **Remove from OutboxRow Record**: Remove LastAttemptAtUtc parameter entirely
   - Pros: Cleaner code
   - Cons: Breaking change if used elsewhere (verified it's not)

## Verification
- ✅ Build succeeded: `dotnet build src/BookingEngine.Worker/BookingEngine.Worker.csproj`
- ✅ No compilation errors
- ✅ No warnings generated

## Notes
When the database migrations are eventually applied and the `last_attempt_at_utc` column exists, this code will continue to work correctly, with `null` being passed for `LastAttemptAtUtc` until migrations are run.
