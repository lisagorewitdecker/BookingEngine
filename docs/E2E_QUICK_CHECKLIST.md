# E2E Test Quick Checklist
## POST /api/bookings Flow Verification

**Date:** _______________  
**Tester:** _______________  
**Status:** ⬜ INCOMPLETE | ⬜ PASSED | ⬜ FAILED

---

## Pre-Test: Services & Setup

- [ ] **API Running** - `pgrep -f "BookingEngine.Api"` returns PID
  - PID: _______________
  
- [ ] **Worker Running** - `pgrep -f "BookingEngine.Worker"` returns PID
  - PID: _______________

- [ ] **API Responds** - `curl -s -k -i https://localhost:7046/ | head -1` returns HTTP/2 404
  - Response: _______________

- [ ] **Database Credentials Found** - `docker ps | grep postgres` shows connection port
  - Docker Port: _______________

- [ ] **Test Tenant Created** - Query confirms tenant exists
  ```sql
  SELECT COUNT(*) FROM tenants 
  WHERE id = '550e8400-e29b-41d4-a716-446655440000'::uuid;
  ```
  - Result: 1 ✅
  
- [ ] **Test Resource Created** - Query confirms resource exists
  ```sql
  SELECT COUNT(*) FROM resources 
  WHERE id = '660e8400-e29b-41d4-a716-446655440001'::uuid;
  ```
  - Result: 1 ✅

- [ ] **Availability Schedules Created** - Query confirms Monday-Friday schedule
  ```sql
  SELECT COUNT(*) FROM availability_schedules 
  WHERE resource_id = '660e8400-e29b-41d4-a716-446655440001'::uuid;
  ```
  - Result: 5 ✅

---

## Test: Booking Creation

- [ ] **SignalR Client Connected** ✅
  - Client type: _______________
  - Connected status: _______________
  
- [ ] **SignalR Client Listening** ✅
  - Event: `BookingUpdated`
  - Handler registered: ⬜ Yes | ⬜ No
  
- [ ] **SignalR Client Joined Tenant Group** ✅
  - Tenant ID: `550e8400-e29b-41d4-a716-446655440000`
  - Join successful: ⬜ Yes | ⬜ No

---

## Test: POST /api/bookings Request

**Request:**
```
POST https://localhost:7046/api/bookings
X-Tenant-Id: 550e8400-e29b-41d4-a716-446655440000
Idempotency-Key: [unique key]
Content-Type: application/json

{
  "resourceId": "660e8400-e29b-41d4-a716-446655440001",
  "customerEmail": "test.guest@example.com",
  "startUtc": "2026-12-01T15:00:00Z",
  "endUtc": "2026-12-01T16:00:00Z"
}
```

- [ ] **Request Sent Successfully** ✅
  - Timestamp: _______________
  - Idempotency Key: _______________

- [ ] **Response HTTP 201 Created** ✅
  - Status Code: 201
  - Response Time: _______________ms
  
- [ ] **Booking ID Received** ✅
  - Booking ID: _______________
  - Response includes all fields: ⬜ Yes | ⬜ No

---

## Test: Outbox Message Verification

**Query (immediately after booking creation):**
```sql
SELECT
  id,
  event_type,
  occurred_at_utc,
  processed_at_utc,
  attempt_count,
  last_error
FROM outbox_messages
WHERE tenant_id = '550e8400-e29b-41d4-a716-446655440000'::uuid
ORDER BY occurred_at_utc DESC
LIMIT 1;
```

- [ ] **Outbox Row Created** ✅
  - Message ID: _______________
  - Event Type: _______________
  - Occurred At: _______________

- [ ] **Message Not Yet Processed** ✅
  - `processed_at_utc IS NULL`: ⬜ Yes | ⬜ No
  - `attempt_count = 0`: ⬜ Yes | ⬜ No
  - `last_error IS NULL`: ⬜ Yes | ⬜ No

---

## Test: Worker Processing (Wait 30+ Seconds)

**Start waiting at:** _______________

- [ ] **Worker Polling** ⏳
  - Wait 30 seconds for worker to poll outbox_messages
  
- [ ] **Re-Query Outbox After 30 Seconds**
  ```sql
  SELECT processed_at_utc, attempt_count, last_error
  FROM outbox_messages
  WHERE id = '[message_id_from_above]';
  ```

- [ ] **Message Processed** ✅
  - `processed_at_utc IS NOT NULL`: ⬜ Yes | ⬜ No
  - Processed timestamp: _______________
  
- [ ] **Attempt Count Incremented** ✅
  - `attempt_count = 1`: ⬜ Yes | ⬜ No
  
- [ ] **No Errors** ✅
  - `last_error IS NULL`: ⬜ Yes | ⬜ No
  - `dead_lettered_at_utc IS NULL`: ⬜ Yes | ⬜ No

---

## Test: SignalR Event Broadcast

- [ ] **SignalR Client Received Event** ✅
  - Event received: ⬜ Yes | ⬜ No
  - Received timestamp: _______________
  - Event payload contains booking data: ⬜ Yes | ⬜ No
  
- [ ] **Event Payload Valid** ✅
  - Booking ID matches: ⬜ Yes | ⬜ No
  - Tenant ID in payload: ⬜ Yes | ⬜ No
  - Customer email matches: ⬜ Yes | ⬜ No
  - Date times match: ⬜ Yes | ⬜ No

---

## Test Results Summary

| Component | Status | Notes |
|-----------|--------|-------|
| **API** | ⬜ ✅ ⬜ ❌ | _______________  |
| **Database Setup** | ⬜ ✅ ⬜ ❌ | _______________ |
| **SignalR Connection** | ⬜ ✅ ⬜ ❌ | _______________ |
| **Booking Creation** | ⬜ ✅ ⬜ ❌ | _______________ |
| **Outbox Persistence** | ⬜ ✅ ⬜ ❌ | _______________ |
| **Worker Processing** | ⬜ ✅ ⬜ ❌ | _______________ |
| **SignalR Broadcast** | ⬜ ✅ ⬜ ❌ | _______________ |
| **OVERALL** | ⬜ PASS ⬜ FAIL | _______________ |

---

## Failure Diagnosis

**If any step failed, check:**

| Failure | Troubleshooting |
|---------|-----------------|
| **Booking returns 404 (Tenant)** | - Verify tenant ID in database<br>- Verify X-Tenant-Id header sent<br>- Check tenant timezone is set |
| **Booking returns 404 (Resource)** | - Verify resource ID in database<br>- Verify resource belongs to tenant<br>- Check resource has availability schedule |
| **Booking returns 422** | - Verify booking time is Mon-Fri 9am-5pm<br>- Check resource buffer minutes<br>- Verify no existing bookings at time |
| **Outbox message not created** | - Check API logs in Aspire Dashboard<br>- Verify booking returned HTTP 201<br>- Check if error occurred before SaveChanges |
| **Message not processed after 30s** | - Check Worker logs for errors<br>- Verify worker process still running<br>- Check database connections<br>- Look at `last_error` column |
| **SignalR client no event** | - Verify hub connection state = Connected<br>- Verify JoinTenantGroup succeeded<br>- Check event listener is registered<br>- Verify tenant ID matches in all places |
| **Broadcast sent but client offline** | - Reconnect SignalR client<br>- Resend booking request<br>- Wait for next worker cycle |

---

## Completion Notes

**Test Completed:** ⬜ Yes | ⬜ No  
**Date Completed:** _______________  
**Total Duration:** _______________  

**Issues Encountered:**
```
_______________________________________________________________________
_______________________________________________________________________
_______________________________________________________________________
```

**Recommended Actions:**
```
_______________________________________________________________________
_______________________________________________________________________
_______________________________________________________________________
```

**Tester Signature:** _______________________________ **Date:** ___________

---

**Reference:** See [E2E_BOOKING_TEST_GUIDE.md](./E2E_BOOKING_TEST_GUIDE.md) for detailed instructions
