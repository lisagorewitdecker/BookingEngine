# Outbox Retry Tracking - Quick Reference

## At a Glance

| Aspect | Details |
|--------|---------|
| **Max Attempts** | 5 per message |
| **Dead-Letter Trigger** | When `attempt_count >= 5` |
| **Error Log Max Size** | 2000 characters |
| **Query Filter** | `processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL AND attempt_count < 5` |
| **Index Strategy** | Filtered index on `(processed_at_utc, dead_lettered_at_utc, occurred_at_utc)` |
| **Poll Interval** | 1000ms (configurable) |
| **Batch Size** | 50 messages per poll (configurable) |

---

## Key Files

```
src/BookingEngine.Api/
├── Common/Persistence/
│   ├── OutboxMessage.cs                    # Entity with retry fields
│   └── AppDbContext.cs                     # EF Core mapping & index
├── Migrations/
│   └── 20261122210524_AddOutboxRetryTracking.cs

src/BookingEngine.Worker/
└── OutboxProcessorWorker.cs                # Retry logic implementation

tests/BookingEngine.UnitTests/
├── OutboxProcessorWorkerMalformedPayloadTests.cs   # 5 tests
└── OutboxRetryTrackingTests.cs                     # 8 new tests
```

---

## SQL Queries

### Dead-Lettered Messages

```sql
SELECT id, event_type, attempt_count, last_attempt_at_utc, last_error
FROM outbox_messages
WHERE dead_lettered_at_utc IS NOT NULL
ORDER BY dead_lettered_at_utc DESC
LIMIT 50;
```

### Retry Statistics

```sql
SELECT
  event_type,
  COUNT(*) as total,
  COUNT(CASE WHEN processed_at_utc IS NOT NULL THEN 1 END) as processed,
  COUNT(CASE WHEN dead_lettered_at_utc IS NOT NULL THEN 1 END) as dead_lettered,
  MAX(attempt_count) as max_attempts,
  AVG(CAST(attempt_count AS DECIMAL)) as avg_attempts
FROM outbox_messages
GROUP BY event_type
ORDER BY total DESC;
```

### Messages by Error Type

```sql
SELECT last_error, COUNT(*) as count
FROM outbox_messages
WHERE dead_lettered_at_utc IS NOT NULL
GROUP BY last_error
ORDER BY count DESC;
```

### Requeue a Dead-Lettered Message

```sql
UPDATE outbox_messages
SET attempt_count = 0,
    dead_lettered_at_utc = NULL,
    last_error = NULL,
    last_attempt_at_utc = NULL
WHERE id = 'your-message-uuid';
```

---

## Entity Properties

```csharp
public int AttemptCount { get; set; }              // How many times processed
public DateTimeOffset? LastAttemptAtUtc { get; set; }  // When last attempt was
public string? LastError { get; set; }             // Error message (≤2000 chars)
public DateTimeOffset? DeadLetteredAtUtc { get; set; } // When quarantined (if at all)
```

---

## Worker Logic

```
For each message in batch:
  1. Increment attempt_count
  2. Record last_attempt_at_utc = NOW()
  3. Try to validate & broadcast
  4. If error:
     - Record last_error (truncated)
     - If attempt_count >= 5:
       - Set dead_lettered_at_utc = NOW()
       - Log ERROR (requires investigation)
     - Else:
       - Log WARNING (retryable)
  5. If success:
     - Set processed_at_utc = NOW()
     - Clear last_error
  6. SaveChanges()

Query next batch:
  - WHERE processed_at_utc IS NULL
  - AND dead_lettered_at_utc IS NULL
  - AND attempt_count < 5
  - ORDER BY occurred_at_utc ASC
  - LIMIT 50
```

---

## Log Messages

### WARNING (Retryable)
```
Outbox message {Id} ({EventType}) failed on attempt {N}/5.
Last error: {ErrorMessage}
```

### ERROR (Max Attempts)
```
Outbox message {Id} ({EventType}) reached max attempts (5) and was dead-lettered.
Message payload: {Payload}
Last error: {ErrorMessage}
```

---

## Troubleshooting

| Symptom | Root Cause | Check |
|---------|-----------|-------|
| Messages keep retrying | Malformed JSON or service down | `SELECT last_error FROM outbox_messages WHERE id = '...'` |
| All messages dead-lettered | Systemic issue | `SELECT DISTINCT last_error FROM outbox_messages WHERE dead_lettered_at_utc IS NOT NULL` |
| Worker keeps crashing | Hub connection lost | Check logs for `HttpRequestException`, restart worker |
| Performance degradation | Too many pending messages | `SELECT COUNT(*) FROM outbox_messages WHERE dead_lettered_at_utc IS NULL AND processed_at_utc IS NULL` |

---

## Testing

```bash
# Run all outbox tests (37 tests)
dotnet test tests/BookingEngine.UnitTests/BookingEngine.UnitTests.csproj \
  --filter "Outbox" -v quiet

# Run only retry tracking tests (8 tests)
dotnet test tests/BookingEngine.UnitTests/BookingEngine.UnitTests.csproj \
  --filter "OutboxRetryTrackingTests" -v quiet

# Run specific test
dotnet test tests/BookingEngine.UnitTests/BookingEngine.UnitTests.csproj \
  --filter "OutboxRetryTrackingTests.ProcessBatch_ExceedsMaxAttempts_MarksDeadLettered"
```

---

## Configuration (appsettings.json)

```json
{
  "OutboxWorker": {
    "ApiBaseUrl": "https://booking-api:7046",
    "HubPath": "/hubs/bookings",
    "BroadcastMethod": "BookingUpdated",
    "PollIntervalMilliseconds": 1000,
    "BatchSize": 50,
    "AllowSelfSignedCertificates": false
  }
}
```

---

## State Diagram

```
┌─────────────┐
│   INSERT    │
│ AttemptCt=0 │
└──────┬──────┘
       │
       ▼
┌──────────────────────────┐
│ ATTEMPT PROCESSING       │
│ AttemptCount++           │
│ LastAttemptAtUtc = NOW() │
└──────┬──────────────────┬┘
       │                  │
   Success            Failure
       │                  │
       ▼                  ▼
┌──────────────┐  ┌──────────────────────┐
│ PROCESSED    │  │ AttemptCount < 5?    │
│ ProcessedAt  │  └──┬──────────────┬────┘
│ = NOW()      │     │              │
└──────────────┘    YES            NO
                     │              │
                     ▼              ▼
              ┌────────────┐  ┌──────────────┐
              │ RETRY WAIT │  │DEAD-LETTERED│
              │ (loop)     │  │DeadLetteredAt│
              └────────────┘  │= NOW()       │
                              └──────────────┘
                              (needs manual intervention)
```

---

## Migration

Already applied via `20261122210524_AddOutboxRetryTracking.cs`:

```sql
ALTER TABLE outbox_messages
  ADD COLUMN attempt_count INT NOT NULL DEFAULT 0,
  ADD COLUMN last_attempt_at_utc TIMESTAMP WITH TIME ZONE,
  ADD COLUMN last_error VARCHAR(2000),
  ADD COLUMN dead_lettered_at_utc TIMESTAMP WITH TIME ZONE;

CREATE INDEX ix_outbox_messages_pending
  ON outbox_messages (processed_at_utc, dead_lettered_at_utc, occurred_at_utc)
  WHERE processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL;
```

---

## Benefits

✅ **Prevents** infinite polling of broken messages  
✅ **Tracks** full retry history with errors  
✅ **Quarantines** automatically at 5 attempts  
✅ **Optimizes** with filtered index  
✅ **Logs** clear diagnostics  
✅ **Tested** with 37 comprehensive tests  
✅ **Production-ready** with multi-tenant support  

---

See [`OUTBOX_RETRY_TRACKING_GUIDE.md`](OUTBOX_RETRY_TRACKING_GUIDE.md) for detailed documentation.
