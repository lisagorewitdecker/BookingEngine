# Outbox Payload Inspection & Extraction Guide

## Overview

Your BookingEngine stores domain events (e.g., `BookingCreatedEvent`) as JSON in the `outbox_messages` table's `payload` column. The JSON is serialized using **`JsonSerializerDefaults.Web`**, which applies **camelCase naming policy** to all property names.

---

## 1. Verify Actual Payload Structure in PostgreSQL

After running `POST /api/bookings` to create a booking, query the database to inspect the latest outbox message:

### Query 1: Pretty-Print the Latest Payload

```sql
SELECT
    "id",
    "event_type",
    "tenant_id",
    "occurred_at_utc",
    "processed_at_utc",
    jsonb_pretty("payload"::jsonb) AS "payload_pretty"
FROM "outbox_messages"
ORDER BY "occurred_at_utc" DESC
LIMIT 1;
```

**Expected output for a `BookingCreatedEvent`:**

```json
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
```

### Query 2: List Top-Level Keys

```sql
SELECT
    "id",
    "event_type",
    jsonb_object_keys("payload"::jsonb) AS "top_level_key"
FROM "outbox_messages"
ORDER BY "occurred_at_utc" DESC
LIMIT 20;
```

This shows all top-level JSON keys without guessing casing.

### Query 3: Extract Specific Fields

```sql
SELECT
    "id",
    "event_type",
    "tenant_id" AS "db_tenant_id",
    "payload"::jsonb ->> 'tenantId'  AS "json_tenant_id_camel",
    "payload"::jsonb ->> 'TenantId'  AS "json_tenant_id_pascal",
    "payload"::jsonb ->> 'bookingId' AS "booking_id"
FROM "outbox_messages"
ORDER BY "occurred_at_utc" DESC
LIMIT 5;
```

---

## 2. JSON Field Names (camelCase)

When serializing domain events with `JsonSerializerDefaults.Web`, all property names are converted to **camelCase**:

| C# Property Name | JSON Key Name |
|---|---|
| `EventId` | `eventId` |
| `OccurredAtUtc` | `occurredAtUtc` |
| `BookingId` | `bookingId` |
| `TenantId` | `tenantId` |
| `ResourceId` | `resourceId` |
| `CustomerEmail` | `customerEmail` |
| `StartUtc` | `startUtc` |
| `EndUtc` | `endUtc` |

---

## 3. How to Extract tenantId in OutboxProcessorWorker

The `tenantId` is **already stored in the `OutboxMessage.TenantId` column** (from `AppDbContext.cs`), so you typically don't need to parse it from the JSON payload. However, if you need to extract it from the JSON, use this approach:

### Option A: Use the Column Value (Recommended)

```csharp
// In OutboxProcessorWorker.cs
var message = new OutboxMessage { 
    Id = messageId,
    TenantId = Guid.Parse("550e8400-e29b-41d4-a716-446655440002"), // Already available
    EventType = "BookingEngine.Api.Common.Domain.BookingCreatedEvent",
    Payload = jsonString
};

// Access directly from the entity property
var tenantId = message.TenantId; // Guid, no parsing needed
```

### Option B: Parse from JSON Payload

If you need to extract `tenantId` from the JSON payload string:

```csharp
using System.Text.Json;

private static Guid? ExtractTenantIdFromPayload(string jsonPayload)
{
    try
    {
        using var doc = JsonDocument.Parse(jsonPayload);
        if (doc.RootElement.TryGetProperty("tenantId", JsonValueKind.String, out var tenantIdElement))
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

## 4. Deserialization Pattern

If you want to fully deserialize the payload back to the domain event (for processing):

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

// If you know the event type from EventType column
if (message.EventType.Contains("BookingCreatedEvent"))
{
    var @event = JsonSerializer.Deserialize<BookingCreatedEvent>(
        message.Payload,
        options);
    
    var tenantId = @event?.TenantId;
}
```

---

## 5. Troubleshooting: Payload Column Type

If your `payload` column is stored as `text` (not `jsonb`):

- Casting to `::jsonb` will work automatically
- But `jsonb_pretty()` and `jsonb_object_keys()` require the data to be valid JSON
- If the column contains literal `\"` escapes or is double-encoded, you may need to decode first

**Check the column type:**

```sql
SELECT column_name, data_type
FROM information_schema.columns
WHERE table_name = 'outbox_messages' AND column_name = 'payload';
```

Expected output: `jsonb` or `text` (both work with `::jsonb` casting).

---

## 6. Quick Reference: Where TenantId Comes From

| Context | TenantId Source |
|---|---|
| **OutboxMessage entity** | `OutboxMessage.TenantId` column in DB (extracted from domain event) |
| **Domain event** | `BookingCreatedEvent.TenantId` property in JSON payload (camelCase: `"tenantId"`) |
| **Booking aggregate** | `Booking.Create(tenantId: tenantId, ...)` |
| **Request context** | `ITenantContext.TenantId` (injected per HTTP request) |

---

## 7. Testing Locally

### Step 1: Create a Booking

```bash
curl -X POST https://localhost:7046/api/bookings \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer <JWT_TOKEN>" \
  -d '{
    "resourceId": "00000000-0000-0000-0000-000000000001",
    "customerEmail": "user@example.com",
    "startUtc": "2026-11-23T10:00:00Z",
    "endUtc": "2026-11-23T11:00:00Z",
    "idempotencyKey": "test-booking-001"
  }'
```

### Step 2: Query Outbox Messages

```bash
# Connect to PostgreSQL
psql -U postgres -d bookingdb -h localhost

# Run the inspection query
SELECT
    "id",
    "event_type",
    "tenant_id",
    jsonb_pretty("payload"::jsonb) AS "payload_pretty"
FROM "outbox_messages"
ORDER BY "occurred_at_utc" DESC
LIMIT 1;
```

---

## 8. Summary

| Item | Value/Location |
|---|---|
| **Payload serialization** | `JsonSerializerDefaults.Web` → camelCase |
| **TenantId in JSON** | `"tenantId"` (lowercase 't', camelCase) |
| **TenantId in DB column** | `OutboxMessage.TenantId` (already a Guid) |
| **For extraction** | Use `message.TenantId` from the entity; parse JSON only if needed |
| **Verification query** | See Query 1 above (pretty-print latest payload) |
