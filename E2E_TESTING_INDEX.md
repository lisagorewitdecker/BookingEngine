# E2E Testing Documentation Index
## Complete Guide to Testing POST /api/bookings Flow

**Last Updated:** November 24, 2026  
**Status:** ✅ All Aspire Services Running  
**Ready for:** End-to-End Testing

---

## 📚 Documentation Overview

This folder contains comprehensive documentation for testing the complete end-to-end flow of booking creation, event outbox persistence, worker processing, and SignalR broadcast.

### Three-Document Strategy

We provide **three complementary documents** optimized for different use cases:

| Document | Purpose | Best For | Size |
|----------|---------|----------|------|
| **E2E_BOOKING_TEST_GUIDE.md** | Comprehensive walkthrough | Learning & detailed testing | 16KB |
| **E2E_QUICK_CHECKLIST.md** | Verification checklist | Quick testing & verification | 6.5KB |
| **TROUBLESHOOTING_E2E_FLOW.md** | Diagnostic guide | Fixing issues & root causes | 16KB |

---

## 🎯 Choose Your Starting Point

### I want to understand the complete flow
→ Start with **E2E_BOOKING_TEST_GUIDE.md**

**Contains:**
- Overview of architecture and flow
- Prerequisites and setup
- Detailed step-by-step instructions
- Expected results at each stage
- Complete reference section

### I need to quickly verify everything works
→ Use **E2E_QUICK_CHECKLIST.md**

**Contains:**
- Fillable checkbox format
- Pre-test setup verification
- Testing steps with pass/fail criteria
- Quick reference for each stage
- Failure diagnosis matrix

### I'm debugging a failed test
→ Refer to **TROUBLESHOOTING_E2E_FLOW.md**

**Contains:**
- Specific error messages and causes
- SQL queries to verify state
- Diagnostic procedures
- Solution procedures with examples
- Log inspection guide

---

## ⚡ 5-Minute Quick Start

### 1. Verify Services Running
```bash
# Check API, Worker, and PostgreSQL
pgrep -f "BookingEngine\|postgres" | wc -l
# Expected: 3+

# Verify API endpoint
curl -s -k https://localhost:7046/ | head -1
# Expected: HTTP/2 404
```

### 2. Create Test Database
```bash
# Find PostgreSQL port
docker ps | grep postgres | awk '{print $(NF-1)}'

# Run setup SQL from E2E_BOOKING_TEST_GUIDE.md, Section "Step 2"
# (Creates tenant, resource, availability schedule)
```

### 3. Connect SignalR Client
- Use any SignalR client (see E2E_BOOKING_TEST_GUIDE.md for examples)
- Connect to: `ws://localhost:7046/hubs/bookings`
- Join tenant group: `JoinTenantGroup("550e8400-e29b-41d4-a716-446655440000")`
- Listen for: `"BookingUpdated"` events

### 4. Create Booking
```bash
curl -X POST "https://localhost:7046/api/bookings" \
  -H "X-Tenant-Id: 550e8400-e29b-41d4-a716-446655440000" \
  -H "Idempotency-Key: test-$(date +%s)" \
  -H "Content-Type: application/json" \
  -d '{
    "resourceId": "660e8400-e29b-41d4-a716-446655440001",
    "customerEmail": "test@example.com",
    "startUtc": "2026-12-01T15:00:00Z",
    "endUtc": "2026-12-01T16:00:00Z"
  }'
```

### 5. Wait & Verify
- Wait 30 seconds for worker to poll
- Check if SignalR client received `BookingUpdated` event
- Query database to verify `outbox_messages.processed_at_utc` is set

---

## 🏗️ System Architecture

```
┌─────────────────────────────────────────────────────────────┐
│                     BookingEngine System                     │
└─────────────────────────────────────────────────────────────┘

┌──────────────────────────────────────────────────────────────┐
│ 1. BOOKING CREATION                                          │
├──────────────────────────────────────────────────────────────┤
│ POST /api/bookings                                           │
│   ↓ CreateBookingCommand                                    │
│   ↓ Validate & Create Aggregate                            │
│   ↓ dbContext.SaveChangesAsync()                           │
│      ├─ INSERT INTO bookings                              │
│      └─ INSERT INTO outbox_messages (with tenantId)       │
│   ↓ Return HTTP 201 Created                              │
└──────────────────────────────────────────────────────────────┘
              ↓ (atomic transaction)
┌──────────────────────────────────────────────────────────────┐
│ 2. OUTBOX PERSISTENCE                                       │
├──────────────────────────────────────────────────────────────┤
│ outbox_messages table                                        │
│ ├─ id: message UUID                                        │
│ ├─ tenant_id: associated tenant                            │
│ ├─ payload: booking event JSON                             │
│ ├─ occurred_at_utc: creation timestamp                     │
│ ├─ processed_at_utc: NULL until worker processes          │
│ └─ attempt_count: 0 initially                             │
└──────────────────────────────────────────────────────────────┘
              ↓ (every ~30 seconds)
┌──────────────────────────────────────────────────────────────┐
│ 3. WORKER PROCESSING                                        │
├──────────────────────────────────────────────────────────────┤
│ BookingEngine.Worker                                         │
│   ↓ Polls outbox_messages for processed_at_utc IS NULL    │
│   ↓ For each row:                                         │
│      ├─ Extract tenantId from JSON payload                │
│      ├─ POST /api/outbox/broadcast (internal endpoint)    │
│      ├─ Update processed_at_utc = NOW()                   │
│      └─ Set attempt_count = 1                             │
└──────────────────────────────────────────────────────────────┘
              ↓ (via IHubContext<BookingsHub>)
┌──────────────────────────────────────────────────────────────┐
│ 4. SIGNALR BROADCAST                                        │
├──────────────────────────────────────────────────────────────┤
│ BookingsHub                                                  │
│   ↓ Broadcast to group: tenant-{tenantId}                 │
│   ↓ Event: "BookingUpdated"                              │
│   ↓ Payload: Full booking event data                      │
│   ↓ Clients in group receive event                        │
└──────────────────────────────────────────────────────────────┘
              ↓
┌──────────────────────────────────────────────────────────────┐
│ 5. CLIENT NOTIFICATION                                      │
├──────────────────────────────────────────────────────────────┤
│ SignalR Connected Clients                                   │
│   ↓ connection.on("BookingUpdated", handler)              │
│   ↓ Display booking to users                              │
└──────────────────────────────────────────────────────────────┘
```

---

## 📋 Testing Workflow

### Pre-Test Setup
```
☐ Verify all services running
☐ Create test tenant & resource in database
☐ Set up availability schedule
☐ Connect SignalR client
☐ Register event listeners
```

### Test Execution
```
☐ Send POST /api/bookings request
☐ Verify HTTP 201 response
☐ Query outbox_messages table
☐ Wait 30 seconds for worker
☐ Re-query outbox_messages (should be processed)
☐ Verify SignalR client received event
```

### Verification
```
☐ Booking record exists in bookings table
☐ Outbox message exists and is processed
☐ Worker logs show successful broadcast
☐ SignalR client received BookingUpdated event
☐ Event payload contains all booking details
```

---

## 🔧 Key Endpoints & URIs

| Component | URI | Protocol | Port |
|-----------|-----|----------|------|
| **API** | https://localhost:7046 | HTTPS | 7046 |
| **SignalR Hub** | ws://localhost:7046/hubs/bookings | WebSocket | 7046 |
| **Aspire Dashboard** | https://localhost:17173 | HTTPS | 17173 |
| **PostgreSQL** | localhost:DOCKER_PORT | TCP | Variable |
| **OpenAPI document (Development only)** | https://localhost:7046/openapi/v1.json | HTTPS | 7046 |

---

## 🧪 Test Data IDs

Use these consistent IDs for testing (can be changed, but keep consistent):

```
Tenant ID:                550e8400-e29b-41d4-a716-446655440000
Resource ID:              660e8400-e29b-41d4-a716-446655440001
Tenant Name:              Test Tenant Alpha
Tenant Timezone:          America/New_York
Resource Name:            Test Conference Room
Resource Buffer:          15 minutes before/after
Availability Schedule:    Mon-Fri, 9:00am-5:00pm local time
```

---

## 📊 Expected Timing

| Stage | Timing |
|-------|--------|
| POST request → Response | Immediate (< 100ms) |
| Booking → Outbox row | Same transaction (immediate) |
| Outbox created → Worker pickup | ~30 seconds (polling interval) |
| Worker broadcast call | ~1-2 seconds |
| SignalR delivery to clients | ~1 second |
| **Total flow end-to-end** | **~35 seconds** |

---

## 🚨 Common Errors & Quick Fixes

| Error | Cause | Fix |
|-------|-------|-----|
| **404 Tenant Not Found** | Missing X-Tenant-Id header or tenant doesn't exist | Add header; create tenant via SQL |
| **404 Resource Not Found** | Resource doesn't exist for tenant | Create resource via SQL |
| **422 Outside Hours** | Booking time outside Mon-Fri 9am-5pm | Adjust booking time |
| **No outbox row created** | SaveChangesAsync failed | Check API logs in Dashboard |
| **Outbox not processing** | Worker not running | Verify worker process; check logs |
| **SignalR no event** | Client not connected/listening | Reconnect; re-register listener |

For detailed troubleshooting, see **TROUBLESHOOTING_E2E_FLOW.md**

---

## 📖 Document Details

### E2E_BOOKING_TEST_GUIDE.md (Comprehensive)

**When to use:** Learning the system, detailed testing  
**Length:** ~16KB (20-30 minute read)

**Sections:**
- Overview & prerequisites
- Step 1: Verify Aspire resources
- Step 2: Prepare test database
- Step 3: SignalR setup
- Step 4: Create booking via API
- Step 5: Verify outbox message
- Step 6: Wait for worker
- Step 7: Verify SignalR receipt
- Architecture & flow explanation
- Commands reference
- Dashboard URLs

---

### E2E_QUICK_CHECKLIST.md (Actionable)

**When to use:** Quick verification, test execution  
**Length:** ~6.5KB (5-10 minute checklist)

**Sections:**
- Pre-test setup checklist
- Booking creation checklist
- Outbox verification checklist
- Worker processing checklist
- SignalR receipt checklist
- Results summary table
- Failure diagnosis matrix
- Notes for findings

---

### TROUBLESHOOTING_E2E_FLOW.md (Diagnostic)

**When to use:** Debugging issues  
**Length:** ~16KB (reference guide)

**Sections:**
- Quick diagnostic commands
- Issue: Booking 404 Tenant Not Found
- Issue: Booking 404 Resource Not Found
- Issue: Booking 422 Outside Hours
- Issue: Outbox Message Missing
- Issue: Outbox Not Processing
- Issue: Broadcast Call Fails
- Issue: SignalR Client No Event
- Issue: Multiple Attempts/Backoff
- Log inspection guide
- Recovery checklist

---

## 🎓 Learning Path

### For New Team Members
1. Read **E2E_BOOKING_TEST_GUIDE.md** – Overview section
2. Run pre-test setup (Step 1-2)
3. Connect SignalR client (Step 3)
4. Execute test following checklist
5. Document findings

### For Quick Verification
1. Use **E2E_QUICK_CHECKLIST.md**
2. Fill in each section
3. Note any failures
4. Use **TROUBLESHOOTING_E2E_FLOW.md** if needed

### For Debugging
1. Check the specific error in **TROUBLESHOOTING_E2E_FLOW.md**
2. Run diagnostic commands
3. Execute solution steps
4. Re-run verification

---

## 💾 Database Queries Reference

### Create Test Data
```sql
-- See E2E_BOOKING_TEST_GUIDE.md, Section "Step 2.2"
```

### Check Outbox Status
```sql
SELECT
  id, event_type, occurred_at_utc,
  processed_at_utc, attempt_count, last_error
FROM outbox_messages
WHERE tenant_id = '550e8400-e29b-41d4-a716-446655440000'::uuid
ORDER BY occurred_at_utc DESC LIMIT 5;
```

### Verify Tenant & Resource
```sql
SELECT * FROM tenants WHERE id = '550e8400-e29b-41d4-a716-446655440000'::uuid;
SELECT * FROM resources WHERE id = '660e8400-e29b-41d4-a716-446655440001'::uuid;
```

For more queries, see **TROUBLESHOOTING_E2E_FLOW.md**

---

## 🔗 Related Documentation

### Existing Docs (in BookingEngine folder)
- `README.md` – Project overview
- `MULTITENANT_SIGNALR_IMPLEMENTATION.md` – Architecture details
- `OUTBOX_OPERATIONS_GUIDE.md` – Outbox pattern documentation
- `TENANT_SCOPED_SIGNALR_TESTING.md` – Additional SignalR guidance

### URLs
- **Aspire Dashboard:** https://localhost:17173
- **OpenAPI document (Development only):** https://localhost:7046/openapi/v1.json
- **Source Code:** `/src/BookingEngine.Api`, `/src/BookingEngine.Worker`

---

## ✅ Checklist: Documentation Complete

- [x] E2E_BOOKING_TEST_GUIDE.md created (comprehensive guide)
- [x] E2E_QUICK_CHECKLIST.md created (actionable checklist)
- [x] TROUBLESHOOTING_E2E_FLOW.md created (diagnostic guide)
- [x] E2E_TESTING_INDEX.md created (this document)
- [x] All Aspire services running
- [x] Database connections verified
- [x] API responding on port 7046
- [x] Worker polling configured
- [x] SignalR hub available
- [x] Ready for E2E testing

---

## 🚀 Next Steps

1. **Quick Start:** Follow the "5-Minute Quick Start" section above
2. **Detailed Test:** Use E2E_BOOKING_TEST_GUIDE.md for comprehensive testing
3. **Verification:** Use E2E_QUICK_CHECKLIST.md to verify each stage
4. **Troubleshooting:** Refer to TROUBLESHOOTING_E2E_FLOW.md if issues arise
5. **Documentation:** Update this guide with any new findings or procedures

---

## 📞 Support

For issues or questions:
1. Check **TROUBLESHOOTING_E2E_FLOW.md** for specific error
2. Review Aspire Dashboard logs: https://localhost:17173
3. Verify system configuration matches documentation
4. Check database state using SQL queries from guides

---

**Documentation Status:** ✅ COMPLETE & READY FOR USE

**Last Verified:** November 24, 2026, 15:25 UTC

**System Status:** 
- ✅ API running on https://localhost:7046
- ✅ Worker polling every ~30 seconds
- ✅ Database ready and accessible
- ✅ SignalR hub available on ws://localhost:7046/hubs/bookings
- ✅ Aspire Dashboard available on https://localhost:17173

---

**Happy Testing! 🎉**
