using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Examples showing how to work with the outbox message payload in OutboxProcessorWorker.
/// 
/// Key points:
/// - Domain events (e.g., BookingCreatedEvent) are serialized to JSON with camelCase naming
/// - The TenantId is available BOTH as:
///   1. OutboxMessage.TenantId (Guid, already parsed)
///   2. Inside the JSON payload as "tenantId" (string, requires parsing)
/// - Use Option A (entity property) for efficiency; use Option B only if needed
/// </summary>

namespace BookingEngine.Worker.PayloadExamples;

public sealed record BookingCreatedEvent(
    Guid EventId,
    DateTime OccurredAtUtc,
    Guid BookingId,
    Guid TenantId,
    Guid ResourceId,
    string CustomerEmail,
    DateTime StartUtc,
    DateTime EndUtc);

public sealed record OutboxRow(
    Guid Id,
    Guid TenantId,
    string EventType,
    string? Payload,
    DateTimeOffset OccurredAtUtc);

public static class PayloadExtractionExamples
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // =========================================================================
    // OPTION A: Use OutboxMessage.TenantId (RECOMMENDED - Most Efficient)
    // =========================================================================
    
    /// <summary>
    /// Recommended: Access TenantId directly from the entity property.
    /// No JSON parsing required; already a Guid.
    /// </summary>
    public static void Example_DirectAccess()
    {
        var message = new OutboxRow(
            Id: Guid.NewGuid(),
            TenantId: Guid.Parse("550e8400-e29b-41d4-a716-446655440002"),
            EventType: "BookingEngine.Api.Common.Domain.BookingCreatedEvent",
            Payload: """{"eventId":"...","bookingId":"...","tenantId":"550e8400-e29b-41d4-a716-446655440002",...}""",
            OccurredAtUtc: DateTimeOffset.UtcNow
        );

        // ✓ This is the most efficient way
        var tenantId = message.TenantId; // Already a Guid
        Console.WriteLine($"Tenant: {tenantId}");
        // Output: Tenant: 550e8400-e29b-41d4-a716-446655440002
    }

    // =========================================================================
    // OPTION B: Extract TenantId from JSON (If you need to verify/parse)
    // =========================================================================

    /// <summary>
    /// Extract tenantId from the JSON payload.
    /// Use this if:
    /// - You want to verify it matches OutboxMessage.TenantId
    /// - You're debugging or logging the parsed event
    /// - The event structure requires deep inspection
    /// </summary>
    public static Guid? ExtractTenantIdFromJsonPayload(string? jsonPayload)
    {
        if (string.IsNullOrWhiteSpace(jsonPayload))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            var root = doc.RootElement;

            // Look for "tenantId" key (camelCase, as per JsonSerializerDefaults.Web)
            if (root.TryGetProperty("tenantId", out var tenantIdElement))
            {
                if (tenantIdElement.ValueKind == JsonValueKind.String)
                {
                    var tenantIdString = tenantIdElement.GetString();
                    if (Guid.TryParse(tenantIdString, out var tenantId))
                    {
                        return tenantId;
                    }
                }
            }

            return null;
        }
        catch (JsonException ex)
        {
            Console.WriteLine($"Failed to parse JSON payload: {ex.Message}");
            return null;
        }
    }

    public static void Example_ExtractFromJson()
    {
        var payload = """
            {
              "eventId": "550e8400-e29b-41d4-a716-446655440000",
              "occurredAtUtc": "2026-11-22T15:42:45.376Z",
              "bookingId": "660f9400-e29b-41d4-a716-446655440001",
              "tenantId": "770g0400-e29b-41d4-a716-446655440002",
              "resourceId": "880h1400-e29b-41d4-a716-446655440003",
              "customerEmail": "user@example.com",
              "startUtc": "2026-11-23T10:00:00Z",
              "endUtc": "2026-11-23T11:00:00Z"
            }
            """;

        var tenantId = ExtractTenantIdFromJsonPayload(payload);
        Console.WriteLine($"Extracted TenantId: {tenantId}");
        // Output: Extracted TenantId: 770g0400-e29b-41d4-a716-446655440002
    }

    // =========================================================================
    // OPTION C: Deserialize Full Event & Extract All Fields
    // =========================================================================

    /// <summary>
    /// Fully deserialize the JSON payload back to a BookingCreatedEvent.
    /// Use this if you need to extract multiple fields or validate the event.
    /// </summary>
    public static BookingCreatedEvent? DeserializePayloadToEvent(
        string eventTypeFullName,
        string? jsonPayload)
    {
        if (string.IsNullOrWhiteSpace(jsonPayload))
        {
            return null;
        }

        try
        {
            // Only deserialize if it's a BookingCreatedEvent
            if (!eventTypeFullName.Contains("BookingCreatedEvent"))
            {
                return null;
            }

            var @event = JsonSerializer.Deserialize<BookingCreatedEvent>(
                jsonPayload,
                JsonOptions);

            return @event;
        }
        catch (JsonException ex)
        {
            Console.WriteLine($"Failed to deserialize event: {ex.Message}");
            return null;
        }
    }

    public static void Example_DeserializeFullEvent()
    {
        var payload = """
            {
              "eventId": "550e8400-e29b-41d4-a716-446655440000",
              "occurredAtUtc": "2026-11-22T15:42:45.376Z",
              "bookingId": "660f9400-e29b-41d4-a716-446655440001",
              "tenantId": "770g0400-e29b-41d4-a716-446655440002",
              "resourceId": "880h1400-e29b-41d4-a716-446655440003",
              "customerEmail": "user@example.com",
              "startUtc": "2026-11-23T10:00:00Z",
              "endUtc": "2026-11-23T11:00:00Z"
            }
            """;

        var @event = DeserializePayloadToEvent(
            "BookingEngine.Api.Common.Domain.BookingCreatedEvent",
            payload);

        if (@event is not null)
        {
            Console.WriteLine($"Event: Booking {event.BookingId} for Tenant {event.TenantId}");
            Console.WriteLine($"  Customer: {event.CustomerEmail}");
            Console.WriteLine($"  Slot: {event.StartUtc:O} to {event.EndUtc:O}");
            // Output:
            // Event: Booking 660f9400-e29b-41d4-a716-446655440001 for Tenant 770g0400-e29b-41d4-a716-446655440002
            //   Customer: user@example.com
            //   Slot: 2026-11-23T10:00:00.0000000Z to 2026-11-23T11:00:00.0000000Z
        }
    }

    // =========================================================================
    // OPTION D: Verify Consistency (TenantId in Entity vs. JSON)
    // =========================================================================

    /// <summary>
    /// Verify that the TenantId in the OutboxMessage entity matches the TenantId in the JSON payload.
    /// Use for debugging or auditing to ensure data consistency.
    /// </summary>
    public static bool VerifyTenantIdConsistency(OutboxRow message)
    {
        // 1. Get TenantId from entity (always available)
        var entityTenantId = message.TenantId;

        // 2. Extract TenantId from JSON payload
        var jsonTenantId = ExtractTenantIdFromJsonPayload(message.Payload);

        // 3. Compare
        if (jsonTenantId == null)
        {
            Console.WriteLine($"Warning: Could not extract tenantId from JSON payload for message {message.Id}");
            return false;
        }

        var consistent = entityTenantId == jsonTenantId;
        if (!consistent)
        {
            Console.WriteLine(
                $"ERROR: TenantId mismatch for message {message.Id}. " +
                $"Entity: {entityTenantId}, JSON: {jsonTenantId}");
        }

        return consistent;
    }

    public static void Example_VerifyConsistency()
    {
        var message = new OutboxRow(
            Id: Guid.NewGuid(),
            TenantId: Guid.Parse("550e8400-e29b-41d4-a716-446655440002"),
            EventType: "BookingEngine.Api.Common.Domain.BookingCreatedEvent",
            Payload: """{"tenantId":"550e8400-e29b-41d4-a716-446655440002",...}""",
            OccurredAtUtc: DateTimeOffset.UtcNow
        );

        var isConsistent = VerifyTenantIdConsistency(message);
        Console.WriteLine($"TenantId consistency check: {(isConsistent ? "PASS" : "FAIL")}");
        // Output: TenantId consistency check: PASS
    }

    // =========================================================================
    // OPTION E: Batch Processing Pattern (As Used in OutboxProcessorWorker)
    // =========================================================================

    /// <summary>
    /// Pattern showing how to safely process a batch of outbox messages.
    /// Demonstrates extracting TenantId and broadcasting to SignalR hub.
    /// </summary>
    public static async Task Example_BatchProcessing()
    {
        var batch = new List<OutboxRow>
        {
            new(
                Id: Guid.NewGuid(),
                TenantId: Guid.Parse("550e8400-e29b-41d4-a716-446655440002"),
                EventType: "BookingEngine.Api.Common.Domain.BookingCreatedEvent",
                Payload: """{"eventId":"...","tenantId":"550e8400-e29b-41d4-a716-446655440002",...}""",
                OccurredAtUtc: DateTimeOffset.UtcNow
            )
        };

        // Recommended: Use the entity property directly
        foreach (var message in batch)
        {
            var tenantId = message.TenantId; // ← Most efficient

            Console.WriteLine($"Broadcasting to tenant {tenantId}: {message.EventType}");
            // await hubConnection.InvokeAsync(
            //     "PublishBookingUpdate",
            //     new BookingUpdateMessage(
            //         message.Id,
            //         message.EventType,
            //         message.OccurredAtUtc,
            //         message.Payload ?? "{}",
            //         tenantId), // ← Use directly
            //     cancellationToken);
        }

        await Task.Delay(100); // Simulate async work
    }

    // =========================================================================
    // JSON FIELD NAME REFERENCE
    // =========================================================================

    /*
     * When serializing with JsonSerializerDefaults.Web, C# property names
     * are automatically converted to camelCase:
     * 
     * C# Property          → JSON Key
     * =====================================
     * EventId              → eventId
     * OccurredAtUtc        → occurredAtUtc
     * BookingId            → bookingId
     * TenantId             → tenantId
     * ResourceId           → resourceId
     * CustomerEmail        → customerEmail
     * StartUtc             → startUtc
     * EndUtc               → endUtc
     * 
     * When extracting from JSON, always use the camelCase key name.
     */
}
