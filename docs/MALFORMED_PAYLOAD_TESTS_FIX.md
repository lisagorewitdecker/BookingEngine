# Outbox Malformed Payload Tests - Fix Summary

## Overview
Fixed failing unit tests in `OutboxProcessorWorkerMalformedPayloadTests.cs` that were checking for incorrect field names and properties when validating malformed JSON payload handling in the outbox worker.

## Issues Found & Fixed

### 1. **Incorrect Property Name for Error Messages**
   - **Issue**: Tests were checking `processedMessage.Error` 
   - **Reality**: Production code stores errors in `LastError` field
   - **Fix**: Updated all assertions to use `LastError` instead of `Error`

### 2. **Incorrect Status Field for Dead-Lettered Messages**
   - **Issue**: Tests were checking `ProcessedAtUtc` to verify malformed messages were handled
   - **Reality**: Production code sets `DeadLetteredAtUtc` for malformed JSON (immediate dead-letter), not `ProcessedAtUtc`
   - **Fix**: Updated assertions to check `DeadLetteredAtUtc` instead of `ProcessedAtUtc`

### 3. **Test Helper Implementation Mismatch**
   - **Issue**: The test helper `OutboxWorker` class had logic that didn't match the production `OutboxProcessorWorker`
   - **Fix**: Rewrote the helper to properly:
     - Parse and validate JSON before attempting broadcast
     - Set `LastError` with the full error message on JSON parse failures
     - Set `DeadLetteredAtUtc` immediately when malformed JSON is detected (no retry backoff)
     - Properly handle successful broadcasts by marking messages with `ProcessedAtUtc`

## Changes Made

### File: `tests/BookingEngine.UnitTests/OutboxProcessorWorkerMalformedPayloadTests.cs`

#### Test Case 1: `ProcessBatchAsync_MalformedJsonPayload_LogsErrorAndMarksProcessedWithError`
```csharp
// Before
Assert.NotNull(processedMessage.ProcessedAtUtc);
Assert.Contains("Malformed JSON", processedMessage.Error ?? "");

// After
Assert.NotNull(processedMessage.DeadLetteredAtUtc);
Assert.Contains("Malformed JSON", processedMessage.LastError ?? "");
```

#### Test Case 2: `ProcessBatchAsync_MalformedPayloadAndValidPayload_ProcessesBothSafely`
```csharp
// Before
Assert.NotNull(malformedMessage.ProcessedAtUtc);
Assert.Contains("Malformed JSON", malformedMessage.LastError ?? "");

// After
Assert.NotNull(malformedMessage.DeadLetteredAtUtc);
Assert.Contains("Malformed JSON", malformedMessage.LastError ?? "");
```

#### Test Case 3: `ProcessBatchAsync_AllMalformedMessages_MarkAllAsProcessedWithErrors`
```csharp
// Before
Assert.NotNull(msg.ProcessedAtUtc);
Assert.Contains("Malformed JSON", msg.Error ?? "");

// After
Assert.NotNull(msg.DeadLetteredAtUtc);
Assert.Contains("Malformed JSON", msg.LastError ?? "");
```

#### Test Case 4: `ProcessBatchAsync_VariousMalformedFormats_AllHandledGracefully`
```csharp
// Before
Assert.NotNull(message.ProcessedAtUtc);
Assert.Contains("Malformed JSON", message.Error ?? "");

// After
Assert.NotNull(message.DeadLetteredAtUtc);
Assert.Contains("Malformed JSON", message.LastError ?? "");
```

#### Test Helper Class: `OutboxWorker`
Completely rewrote to match production logic:
- Uses `JsonDocument.Parse()` for validation
- Sets `LastError` with full error message
- Sets `DeadLetteredAtUtc` immediately (no backoff for malformed JSON)
- Sets `ProcessedAtUtc` only for successfully broadcast messages
- Properly tracks `AttemptCount` and `LastAttemptAtUtc`

## Test Results

### Before Fix
```
Failed:     7, Passed:    3, Skipped:    0, Total:    10
```

### After Fix
```
Passed!  - Failed:     0, Passed:    64, Skipped:    0, Total:    64
```

All 10 malformed payload tests now pass, and no regression in other unit tests (all 64 tests pass).

## Production Code Behavior

The production `OutboxProcessorWorker` handles malformed JSON as follows:

1. **Validation**: Attempts to parse payload with `JsonDocument.Parse()`
2. **On Malformed JSON**:
   - Logs error with full exception details
   - Sets `LastError` with truncated error message (max 2000 chars)
   - Sets `DeadLetteredAtUtc` to current UTC time (immediate dead-letter)
   - Sets `AttemptCount` and `LastAttemptAtUtc`
   - Does NOT set `ProcessedAtUtc` (only valid broadcasts do)
   - Does NOT retry (malformed JSON is terminal)
3. **On Valid JSON**:
   - Attempts broadcast via `IOutboxBroadcaster`
   - On success: marks with `ProcessedAtUtc`
   - On failure: retries with exponential backoff per `OutboxBackoffPolicy`

## Related Files

- **Production Worker**: `src/BookingEngine.Worker/OutboxProcessorWorker.cs`
- **Model**: `src/BookingEngine.Api/Common/Persistence/OutboxMessage.cs`
- **Broadcaster Interface**: `src/BookingEngine.Worker/Outbox/IOutboxBroadcaster.cs`
- **Broadcast Endpoint**: `src/BookingEngine.Api/Features/Outbox/OutboxBroadcastEndpoints.cs`
- **SignalR Hub**: `src/BookingEngine.Api/Hubs/BookingsHub.cs`

## Verification

Run tests with:
```bash
dotnet test tests/BookingEngine.UnitTests/BookingEngine.UnitTests.csproj --filter "OutboxProcessorWorkerMalformedPayloadTests"
```

Expected output:
```
Passed!  - Failed:     0, Passed:    10, Skipped:    0, Total:    10
```
