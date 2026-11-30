# OutboxProcessorWorker: TenantId Extraction Integration Guide

## Current Implementation Status

Your **OutboxProcessorWorker** already correctly handles `TenantId`:

```csharp
// From OutboxProcessorWorker.cs (line ~175)
var message = new OutboxRow(
    m.Id, 
    m.TenantId,          // ← Already extracted from OutboxMessage entity
    m.EventType, 
    m.Payload, 
    m.OccurredAtUtc);

// Later, when broadcasting (line ~210)
await hubConnection.InvokeAsync(
    BookingsHub.PublishMethodName,
    new BookingUpdateMessage(
        message.Id,
        message.EventType,
        message.OccurredAtUtc,
        payload,
        message.TenantId),  // ← Used directly here
    ct);
```

**Key point:** The `TenantId` is already available as `OutboxMessage.TenantId` (a Guid), extracted directly from the database column. No JSON parsing needed.

---

## When You MIGHT Need to Extract TenantId from JSON

You would only need to extract from the JSON payload if:

1. **Verifying consistency** — Debug/audit to ensure JSON "tenantId" matches the DB column
2. **Event replay/forensics** — Re-processing old events where you want to inspect the original payload
3. **Custom routing logic** — Building a middleware that routes based on event content rather than the DB column

---

## Integration Examples

### Example 1: Logging the Full Event (Debugging)

If you want to log the full deserialized event for troubleshooting:

```csharp
// In OutboxProcessorWorker.cs, in the ProcessBatchAsync method

foreach (var message in batch)
{
    string payload = message.Payload ?? "{}";

    try
    {
        // Extract tenantId from JSON for logging
        var tenantFromJson = ExtractTenantIdFromJsonPayload(payload);
        
        _logger.LogInformation(
            "Processing outbox message {MessageId} for tenant {DbTenantId} (JSON: {JsonTenantId})",
            message.Id,
            message.TenantId,
            tenantFromJson);

        await hubConnection.InvokeAsync(
            BookingsHub.PublishMethodName,
            new BookingUpdateMessage(
                message.Id,
                message.EventType,
                message.OccurredAtUtc,
                payload,
                message.TenantId),
            ct);

        processedIds.Add(message.Id);
    }
    catch (Exception ex)
    {
        _logger.LogError(ex, "Error processing message {MessageId}", message.Id);
    }
}

private static Guid? ExtractTenantIdFromJsonPayload(string? jsonPayload)
{
    if (string.IsNullOrWhiteSpace(jsonPayload))
        return null;

    try
    {
        using var doc = JsonDocument.Parse(jsonPayload);
        if (doc.RootElement.TryGetProperty("tenantId", out var tenantIdElement) &&
            tenantIdElement.ValueKind == JsonValueKind.String)
        {
            var tenantIdString = tenantIdElement.GetString();
            if (Guid.TryParse(tenantIdString, out var tenantId))
            {
                return tenantId;
            }
        }
        return null;
    }
    catch (JsonException)
    {
        return null;
    }
}
```

---

### Example 2: Consistency Check (Audit)

If you want to verify the JSON payload is consistent with the DB column:

```csharp
private async Task<int> ProcessBatchAsync(HubConnection hubConnection, CancellationToken stoppingToken)
{
    // ... existing code ...

    foreach (var message in batch)
    {
        string payload = message.Payload ?? "{}";

        try
        {
            // Verify consistency
            if (!VerifyTenantIdConsistency(message))
            {
                _logger.LogWarning(
                    "TenantId mismatch detected for message {MessageId}. " +
                    "DB column and JSON payload differ.",
                    message.Id);
                // Optionally: skip processing, mark as error, or retry
                continue;
            }

            await hubConnection.InvokeAsync(
                BookingsHub.PublishMethodName,
                new BookingUpdateMessage(
                    message.Id,
                    message.EventType,
                    message.OccurredAtUtc,
                    payload,
                    message.TenantId),
                ct);

            processedIds.Add(message.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing message {MessageId}", message.Id);
        }
    }

    // ... rest of method ...
}

private static bool VerifyTenantIdConsistency(OutboxRow message)
{
    var jsonTenantId = ExtractTenantIdFromJsonPayload(message.Payload);
    
    if (jsonTenantId == null)
        return false;

    return message.TenantId == jsonTenantId;
}
```

---

### Example 3: Dynamic Event Deserialization (Advanced)

If you need to fully deserialize the event and extract additional fields:

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

private static readonly JsonSerializerOptions JsonOptions = 
    new(JsonSerializerDefaults.Web);

private async Task<int> ProcessBatchAsync(HubConnection hubConnection, CancellationToken stoppingToken)
{
    // ... existing code ...

    foreach (var message in batch)
    {
        string payload = message.Payload ?? "{}";

        try
        {
            // Optionally deserialize and inspect the event
            if (message.EventType.Contains("BookingCreatedEvent"))
            {
                var @event = JsonSerializer.Deserialize<BookingCreatedEvent>(
                    payload,
                    JsonOptions);

                if (@event?.TenantId != message.TenantId)
                {
                    _logger.LogWarning(
                        "Event deserialization mismatch for {MessageId}: " +
                        "Event.TenantId={EventTenantId}, Message.TenantId={MessageTenantId}",
                        message.Id,
                        @event?.TenantId,
                        message.TenantId);
                }
            }

            await hubConnection.InvokeAsync(
                BookingsHub.PublishMethodName,
                new BookingUpdateMessage(
                    message.Id,
                    message.EventType,
                    message.OccurredAtUtc,
                    payload,
                    message.TenantId),
                ct);

            processedIds.Add(message.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing message {MessageId}", message.Id);
        }
    }

    // ... rest of method ...
}

// Add these event record definitions to match your domain
public sealed record BookingCreatedEvent(
    Guid EventId,
    DateTime OccurredAtUtc,
    Guid BookingId,
    Guid TenantId,
    Guid ResourceId,
    string CustomerEmail,
    DateTime StartUtc,
    DateTime EndUtc);
```

---

## Recommendation: What Should You Do?

### **Most Common Case:** Stick with Current Implementation ✓

Your current code is already optimal:

```csharp
// Use message.TenantId directly (fastest, no parsing)
await hubConnection.InvokeAsync(
    BookingsHub.PublishMethodName,
    new BookingUpdateMessage(
        message.Id,
        message.EventType,
        message.OccurredAtUtc,
        payload,
        message.TenantId),  // ← Perfect as-is
    ct);
```

### **If You Add Logging:** Use Example 1

Add JSON extraction only if you need to log the event details for debugging.

### **If You Add Verification:** Use Example 2

Add consistency checks only if you're auditing data integrity or handling migration/replay scenarios.

---

## Summary Table

| Scenario | Method | Location |
|---|---|---|
| **Current usage** | `message.TenantId` (entity property) | OutboxProcessorWorker, line ~210 |
| **Logging/debugging** | `ExtractTenantIdFromJsonPayload()` | Add helper method |
| **Consistency audit** | `VerifyTenantIdConsistency()` | Add helper method |
| **Full event replay** | `JsonSerializer.Deserialize<T>()` | Add event deserialization |
| **Performance** | ✓ Current is best | No change needed |

---

## Testing Your Integration

If you add any of the examples above, test them:

```csharp
[Fact]
public void ExtractTenantIdFromJsonPayload_WithValidGuid_ReturnsGuid()
{
    var payload = """{"tenantId":"550e8400-e29b-41d4-a716-446655440002"}""";
    var result = ExtractTenantIdFromJsonPayload(payload);
    
    Assert.Equal(Guid.Parse("550e8400-e29b-41d4-a716-446655440002"), result);
}

[Fact]
public void VerifyTenantIdConsistency_WhenMatchesExpected_ReturnsTrue()
{
    var tenantId = Guid.Parse("550e8400-e29b-41d4-a716-446655440002");
    var message = new OutboxRow(
        Guid.NewGuid(),
        tenantId,
        "BookingCreatedEvent",
        $$$"""{"tenantId":"{tenantId}"}""",
        DateTimeOffset.UtcNow);
    
    Assert.True(VerifyTenantIdConsistency(message));
}
```

---

## Related Files

- [OutboxProcessorWorker.cs](../src/BookingEngine.Worker/OutboxProcessorWorker.cs) — Current implementation
- [OUTBOX_PAYLOAD_INSPECTION_GUIDE.md](./OUTBOX_PAYLOAD_INSPECTION_GUIDE.md) — How to inspect payloads in PostgreSQL
- [OUTBOX_PAYLOAD_EXTRACTION_EXAMPLES.cs](../OUTBOX_PAYLOAD_EXTRACTION_EXAMPLES.cs) — Detailed C# examples
