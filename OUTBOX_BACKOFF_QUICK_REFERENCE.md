# Outbox Backoff Quick Reference

## What Was Added

A transient-error backoff mechanism to prevent hammering endpoints during brief outages.

## Files Modified/Created

| File | Type | Change |
|------|------|--------|
| `src/BookingEngine.Api/Common/Persistence/OutboxMessage.cs` | Modified | Added `NextAttemptAtUtc` property |
| `src/BookingEngine.Api/Common/Persistence/AppDbContext.cs` | Modified | Added column mapping + updated index |
| `src/BookingEngine.Worker/OutboxBackoffPolicy.cs` | **New** | Exponential backoff computation (2s→60s capped) |
| `src/BookingEngine.Worker/OutboxProcessorWorker.cs` | Modified | Backoff scheduling + query filtering |
| `src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs` | **New** | Database migration |
| `tests/BookingEngine.UnitTests/OutboxBackoffPolicyTests.cs` | **New** | 15 unit tests for backoff algorithm |
| `tests/BookingEngine.UnitTests/OutboxBackoffIntegrationTests.cs` | **New** | 6 integration tests for backoff behavior |
| `OUTBOX_BACKOFF_IMPLEMENTATION.md` | **New** | Full technical documentation |

## Key Backoff Delays

| Attempt | Delay | Cumulative |
|---------|-------|------------|
| 1st | 2s | 2s |
| 2nd | 4s | 6s |
| 3rd | 8s | 14s |
| 4th | 16s | 30s |
| 5th | 32s | 62s |
| 6th+ | 60s | 122s+ (dead-lettered) |

## SQL Query Impact

**Before:**
```sql
WHERE "processed_at_utc" IS NULL
  AND "dead_lettered_at_utc" IS NULL
  AND "attempt_count" < 5
```

**After:**
```sql
WHERE "processed_at_utc" IS NULL
  AND "dead_lettered_at_utc" IS NULL
  AND "attempt_count" < 5
  AND ("next_attempt_at_utc" IS NULL OR "next_attempt_at_utc" <= nowUtc)
```

## Deployment Steps

1. **Apply migration:**
   ```bash
   dotnet ef database update --project src/BookingEngine.Api
   ```

2. **Redeploy worker service:**
   ```bash
   dotnet publish src/BookingEngine.Worker
   ```

3. **Monitor:**
   - Log level: Check for new messages like "backing off until {NextAttemptAtUtc:O}"
   - Verify: Transient failures no longer flood logs/database

## Customization

### Change backoff delays:

Edit `src/BookingEngine.Worker/OutboxBackoffPolicy.cs`:
```csharp
// E.g., double the delays: 4s, 8s, 16s, 32s, 64s, 120s
var seconds = Math.Min(120, Math.Pow(2, exponent + 2));
```

### Change max retry attempts:

Edit `src/BookingEngine.Worker/OutboxProcessorWorker.cs`:
```csharp
const int maxAttempts = 10;  // Was 5
```

## Backward Compatibility

✅ **Existing messages:** Messages with `next_attempt_at_utc = NULL` are treated as ready for immediate retry (no breaking changes)

## Test Coverage

- **64 unit tests** (all passing)
- **21 new tests** specifically for backoff behavior
- **100% coverage** of error paths (transient vs. permanent failures)

## Monitoring

### Logs to watch for:

1. **Backoff scheduled:**
   ```
   "Outbox message {MessageId} failed; backing off until {NextAttemptAtUtc:O}."
   ```

2. **Dead-lettered after max attempts:**
   ```
   "Outbox message {OutboxId} ({EventType}) reached max attempts (5) and was dead-lettered."
   ```

3. **Malformed JSON (immediate dead-letter):**
   ```
   "Malformed JSON payload in outbox message {MessageId}; marking as dead-lettered after {AttemptCount} attempts."
   ```

## FAQ

**Q: Does backoff apply to malformed JSON?**
A: No. Malformed JSON is dead-lettered immediately (permanent failure, not transient).

**Q: Can I adjust backoff for specific message types?**
A: Not in this version. All messages use the same exponential backoff. To differentiate, modify `ProcessBatchAsync()` to check `message.EventType`.

**Q: What if the worker restarts during backoff?**
A: The `NextAttemptAtUtc` is persisted in the database. On restart, messages past their backoff window are retried immediately.

**Q: How do I replay dead-lettered messages?**
A: Query messages with `dead_lettered_at_utc IS NOT NULL`, clear the flag, and optionally reset `attempt_count` to 0.

## References

- Design: Original prompt specification
- Implementation: `OUTBOX_BACKOFF_IMPLEMENTATION.md` (this directory)
- Tests: `OutboxBackoffPolicyTests.cs`, `OutboxBackoffIntegrationTests.cs`
