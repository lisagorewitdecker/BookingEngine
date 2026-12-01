# Outbox Payload & TenantId: Quick Reference Card

## 🎯 TenantId Availability

| Location | Type | How to Access |
|---|---|---|
| **OutboxMessage.TenantId** | `Guid` | `message.TenantId` (direct property) |
| **JSON Payload** | `string` | `payload ->> 'tenantId'` (PostgreSQL) or parse |
| **Domain Event** | `Guid` | Inside serialized event in payload |

---

## 🔍 JSON Payload Structure (camelCase)

```json
{
  "eventId": "00000000-0000-0000-0000-000000000001",
  "occurredAtUtc": "2026-11-22T15:42:45.376Z",
  "bookingId": "00000000-0000-0000-0000-000000000002",
  "tenantId": "00000000-0000-0000-0000-000000000003",
  "resourceId": "00000000-0000-0000-0000-000000000004",
  "customerEmail": "user@example.com",
  "startUtc": "2026-11-23T10:00:00Z",
  "endUtc": "2026-11-23T11:00:00Z"
}
```

**Key:** All fields are **camelCase** (thanks to `JsonSerializerDefaults.Web`)

---

## 📊 Inspect Payloads in PostgreSQL

### Query 1: See Latest Payload (Pretty-Printed)
```sql
SELECT jsonb_pretty("payload"::jsonb), "tenant_id"
FROM "outbox_messages"
ORDER BY "occurred_at_utc" DESC LIMIT 1;
```

### Query 2: Extract tenantId from JSON
```sql
SELECT "id", "payload"::jsonb ->> 'tenantId' AS "json_tenant_id"
FROM "outbox_messages"
ORDER BY "occurred_at_utc" DESC LIMIT 5;
```

### Query 3: Compare DB Column vs. JSON
```sql
SELECT 
  "id",
  "tenant_id" AS "db_tenant_id",
  "payload"::jsonb ->> 'tenantId' AS "json_tenant_id"
FROM "outbox_messages"
WHERE ("tenant_id"::text) != ("payload"::jsonb ->> 'tenantId')
ORDER BY "occurred_at_utc" DESC;
```

---

## 🛠️ C# Usage Patterns

### Pattern 1: Use Entity Property (RECOMMENDED)
```csharp
// Fastest: No parsing, already a Guid
var tenantId = message.TenantId;
```

### Pattern 2: Extract from JSON (If Needed)
```csharp
// For debugging/auditing
Guid? tenantId = null;
using var doc = JsonDocument.Parse(payload);
if (doc.RootElement.TryGetProperty("tenantId", out var elem))
{
    if (Guid.TryParse(elem.GetString(), out var id))
        tenantId = id;
}
```

### Pattern 3: Full Event Deserialization
```csharp
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var @event = JsonSerializer.Deserialize<BookingCreatedEvent>(payload, options);
var tenantId = @event?.TenantId;
```

---

## ✅ Current Implementation (OutboxProcessorWorker)

**You're already doing it correctly!**

```csharp
// Line ~175: Extract from OutboxMessage entity
var message = new OutboxRow(
    m.Id, 
    m.TenantId,          // ← Already available as Guid
    m.EventType, 
    m.Payload, 
    m.OccurredAtUtc);

// Line ~210: Use directly
await hubConnection.InvokeAsync(
    BookingsHub.PublishMethodName,
    new BookingUpdateMessage(
        message.Id,
        message.EventType,
        message.OccurredAtUtc,
        payload,
        message.TenantId),  // ← Perfect
    ct);
```

**No changes needed!** The `TenantId` is already correctly extracted from the database column.

---

## 🧪 Testing Locally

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
    "idempotencyKey": "test-001"
  }'
```

### Step 2: Query the Database
```bash
psql -U postgres -d bookingdb -h localhost \
  -c "SELECT jsonb_pretty(\"payload\"::jsonb) FROM \"outbox_messages\" ORDER BY \"occurred_at_utc\" DESC LIMIT 1;"
```

---

## 🚀 When to Add JSON Extraction

| Scenario | Add Code? | Reason |
|---|---|---|
| Use in OutboxProcessorWorker | ❌ No | Already using `message.TenantId` |
| Debug/log full event | ✅ Yes | Use Example 1: Extract & log |
| Verify data consistency | ✅ Yes | Use Example 2: Consistency check |
| Replay/forensics | ✅ Yes | Use Example 3: Full deserialization |
| General broadcast | ❌ No | Current implementation is optimal |

---

## 📋 Field Name Mapping

| C# Property | JSON Key | Type |
|---|---|---|
| `EventId` | `eventId` | Guid (string in JSON) |
| `OccurredAtUtc` | `occurredAtUtc` | DateTime (ISO string) |
| `BookingId` | `bookingId` | Guid (string) |
| **`TenantId`** | **`tenantId`** | **Guid (string)** |
| `ResourceId` | `resourceId` | Guid (string) |
| `CustomerEmail` | `customerEmail` | string |
| `StartUtc` | `startUtc` | DateTime (ISO string) |
| `EndUtc` | `endUtc` | DateTime (ISO string) |

---

## 📚 Documentation Files

1. **[OUTBOX_PAYLOAD_INSPECTION_GUIDE.md](./OUTBOX_PAYLOAD_INSPECTION_GUIDE.md)**
   - How to inspect payloads in PostgreSQL
   - Query examples with output
   - Troubleshooting tips

2. **[OUTBOX_PAYLOAD_EXTRACTION_EXAMPLES.cs](../OUTBOX_PAYLOAD_EXTRACTION_EXAMPLES.cs)**
   - Five detailed C# examples
   - Option A through E patterns
   - Unit test examples

3. **[OUTBOXPROCESSORWORKER_TENANTID_INTEGRATION.md](./OUTBOXPROCESSORWORKER_TENANTID_INTEGRATION.md)**
   - How to integrate into actual code
   - When to add logging/verification
   - Integration patterns with examples

---

## 💡 Key Takeaways

✅ **TenantId is in TWO places:**
- Database column: `outbox_messages.tenant_id` (Guid)
- JSON payload: `payload ->> 'tenantId'` (string, camelCase)

✅ **Use the database column** (fastest, no parsing)

✅ **Current implementation is correct** (no changes needed)

❓ **Need to verify consistency?** Use the SQL query in Query 3 above

❌ **Don't double-parse** — Entity property is enough for broadcasting

---

## 🔗 Related Code

- [OutboxProcessorWorker.cs](../src/BookingEngine.Worker/OutboxProcessorWorker.cs)
- [AppDbContext.cs](../src/BookingEngine.Api/Common/Persistence/AppDbContext.cs)
- [BookingEvents.cs](../src/BookingEngine.Api/Common/Domain/BookingEvents.cs)
- [ConvertDomainEventsToOutboxMessagesInterceptor.cs](../src/BookingEngine.Api/Common/Persistence/Interceptors/ConvertDomainEventsToOutboxMessagesInterceptor.cs)
