# Outbox Worker Polling Error Fix

## Problem
The OutboxProcessorWorker had potential error handling issues that could cause the error log message "Error while polling and broadcasting outbox messages" even when there wasn't a critical issue. Additionally, there was an issue with how successfully processed messages were being marked.

## Issues Fixed

### 1. Exception Handling in ExecuteAsync Loop
**Issue:** When an exception occurred in `ProcessBatchAsync`, the error was logged correctly, but then `Task.Delay` was called with the cancellation token. If the cancellation token was already cancelled (which it might be if we're shutting down), `Task.Delay` would throw `OperationCanceledException` again, which would propagate uncaught and potentially cause additional logging or issues.

**Solution:** Wrapped the `Task.Delay` call in a try-catch block to properly handle cancellation during the retry delay.

```csharp
catch (Exception ex)
{
    _logger.LogError(ex, "Error while polling and broadcasting outbox messages.");
    try
    {
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
    }
    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
    {
        break;
    }
}
```

### 2. SQL Query for Marking Processed Messages
**Issue:** 
- The code was building a `parameterString` variable that was never used
- The SQL query attempted to use `ANY(ARRAY[...])` with direct value insertion, which is not type-safe
- The `ExecuteSqlInterpolatedAsync` was being misused with an array being passed directly into the SQL template

**Solution:** 
- Changed to use `ExecuteSqlRawAsync` with proper parameter binding
- Used PostgreSQL's native `ANY()` operator with an array parameter, which is properly parameterized and type-safe
- Removed the unused `parameterString` variable

```csharp
// Mark successfully processed messages
if (processedIds.Count > 0)
{
    _logger.LogInformation("Marking {ProcessedCount} messages as processed.", processedIds.Count);

    // Update processed messages using EF Core with proper parameter binding
    await dbContext.Database.ExecuteSqlRawAsync(
        "UPDATE \"outbox_messages\" SET \"processed_at_utc\" = {0} WHERE \"id\" = ANY({1})",
        nowUtc,
        processedIds.ToArray(),
        ct);
}
```

## Changes Made

### File: `src/BookingEngine.Worker/OutboxProcessorWorker.cs`

1. **Lines 46-67**: Enhanced `ExecuteAsync` method with proper exception handling for cancellation during retry delay
2. **Lines 379-390**: Fixed the update query for marking processed messages with proper parameterization

## Verification

### Unit Tests
All 64 unit tests pass successfully:
```
Passed!  - Failed: 0, Passed: 64, Skipped: 0, Total: 64
```

The following tests specifically validate outbox processing:
- `OutboxProcessorWorkerMalformedPayloadTests` (10 tests) - All passing ✅
- `OutboxProcessorWorkerDeadLetterTests` - All passing ✅

### Build
Build completed with no errors or warnings:
```
Build succeeded.
0 Warning(s), 0 Error(s)
```

## Impact
- **Reliability**: Better error handling during graceful shutdown
- **Data Integrity**: Properly parameterized SQL queries prevent potential SQL injection vulnerabilities
- **Performance**: No performance impact; same batch processing logic applies
- **Compatibility**: Uses standard PostgreSQL array operations with proper parameter binding

## Expected Behavior After Fix
1. The worker should still log "Error while polling and broadcasting outbox messages" only when genuine errors occur
2. During shutdown, cancellation tokens are properly respected and the worker exits cleanly
3. Successfully processed messages are correctly marked with `processed_at_utc` timestamp
4. No SQL injection vulnerabilities from direct value insertion

## Testing Recommendations
1. Monitor the worker logs during normal operation - should NOT see the error message
2. Verify that outbox messages are successfully marked as processed in the database
3. Test graceful shutdown by cancelling the worker - should exit cleanly without spurious errors
4. Run integration tests with the full application stack to verify end-to-end functionality
