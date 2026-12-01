# Outbox Worker Error - Documentation Index

## 🚨 You Reported

**Error:** `Error while polling and broadcasting outbox messages.`

---

## 📚 Documentation Created (3 Files)

### 1. **WORKER_ERROR_RESPONSE_SUMMARY.md** ⭐ START HERE
- **Read Time:** 5 minutes
- **Best For:** Understanding what happened & quick fixes
- **Contains:**
  - Explanation of what the error means
  - 5-minute fix procedure
  - 8 common errors with specific fixes
  - Verification test
  - Decision tree for which guide to use next

**When to Use:**
- You need a quick fix NOW
- You want to understand the error
- You're new to this system

---

### 2. **OUTBOX_WORKER_ERROR_QUICK_FIX.md** ⚡ FAST REFERENCE
- **Read Time:** 1-2 minutes
- **Best For:** Experienced users who know their error type
- **Contains:**
  - 60-second diagnosis
  - 15+ common errors with copy-paste fixes
  - Minimal explanations (action-oriented)
  - Quick verification

**When to Use:**
- You've seen this error before
- You just need the fix command
- You're in a hurry

---

### 3. **OUTBOX_WORKER_ERROR_DIAGNOSIS.md** 🔍 COMPREHENSIVE
- **Read Time:** 15-30 minutes
- **Best For:** Deep understanding & systematic debugging
- **Contains:**
  - 7 root causes with detailed analysis
  - Pre-flight checklists
  - 5-step diagnostic procedures
  - SQL queries and bash commands
  - Error flow diagrams
  - Implementation details
  - Recovery procedures
  - Log inspection guide

**When to Use:**
- You need to understand the system
- Quick fixes didn't work
- You want to prevent future issues
- You're debugging for the first time

---

## 🎯 Quick Decision Guide

### "Fix it in 60 seconds!"
→ Read: **OUTBOX_WORKER_ERROR_QUICK_FIX.md**  
→ Find your error  
→ Run the fix  
→ Done

### "What happened here?"
→ Read: **WORKER_ERROR_RESPONSE_SUMMARY.md**  
→ Understand the error  
→ Use error table to find fix  
→ Apply & verify

### "I need to debug this properly"
→ Read: **OUTBOX_WORKER_ERROR_DIAGNOSIS.md**  
→ Follow 5-step diagnostic procedure  
→ Execute provided SQL & bash commands  
→ Understand root cause  
→ Apply permanent fix

### "I'm stuck and need everything"
→ Start: **WORKER_ERROR_RESPONSE_SUMMARY.md** (5 min)  
→ Then: **OUTBOX_WORKER_ERROR_DIAGNOSIS.md** (30 min)  
→ Follow procedures systematically  
→ Enable debug logging if needed

---

## 🔄 Recommended Workflow

### First Time (New to System)
1. **WORKER_ERROR_RESPONSE_SUMMARY.md** - Understand error
2. **OUTBOX_WORKER_ERROR_DIAGNOSIS.md** - Learn system
3. **Source code walkthrough** - See implementation

### Subsequent Errors (Familiar with System)
1. **OUTBOX_WORKER_ERROR_QUICK_FIX.md** - Find matching error
2. **Apply fix** - Run command from guide
3. **Verify** - Run test script

### Emergency/Production Issue
1. **OUTBOX_WORKER_ERROR_QUICK_FIX.md** - 60-second fix
2. **Verify working** - Run test
3. **Post-mortem** - Use DIAGNOSIS guide later

---

## 📋 Error Types Covered

| Error Category | Documents | Count |
|---|---|---|
| Database Connection | All 3 | 4 errors |
| API Connectivity | All 3 | 3 errors |
| Dependency Injection | All 3 | 2 errors |
| Configuration | All 3 | 2 errors |
| Schema/Migration | All 3 | 2 errors |
| **Total Specific Errors** | **All 3** | **15+ errors** |

---

## 🎓 What You'll Learn

After reading these guides, you'll understand:

✅ Where the error occurs (OutboxProcessorWorker.cs line 68)  
✅ What it means (catch-all exception fired)  
✅ How the outbox pattern works  
✅ How Worker communicates with API  
✅ How to diagnose issues systematically  
✅ How to query and inspect the database  
✅ How to test components individually  
✅ How to monitor Worker health  
✅ How to debug production issues  

---

## 🧪 Testing & Verification

Each guide includes verification tests:

```bash
# Universal test (works with all 3 guides)
# 1. Create test message
PGPASSWORD="" psql -h 127.0.0.1 -p {PORT} -U postgres -d bookingdb << 'SQL'
INSERT INTO outbox_messages 
  (id, tenant_id, event_type, payload, occurred_at_utc)
VALUES (gen_random_uuid(), '550e8400-e29b-41d4-a716-446655440000'::uuid, 
        'TestEvent', '{"tenantId":"550e8400-e29b-41d4-a716-446655440000"}', NOW());
SQL

# 2. Wait 5 seconds for Worker to process
sleep 5

# 3. Check if processed
PGPASSWORD="" psql -h 127.0.0.1 -p {PORT} -U postgres -d bookingdb << 'SQL'
SELECT processed_at_utc, attempt_count, last_error 
FROM outbox_messages ORDER BY occurred_at_utc DESC LIMIT 1;
SQL

# Expected: processed_at_utc NOT NULL, attempt_count = 1, last_error = NULL
```

---

## 📂 File Locations

```
BookingEngine/
├── WORKER_ERROR_RESPONSE_SUMMARY.md ........... (Read First)
├── OUTBOX_WORKER_ERROR_QUICK_FIX.md .......... (Fast Reference)
├── OUTBOX_WORKER_ERROR_DIAGNOSIS.md .......... (Deep Dive)
└── src/
    ├── BookingEngine.Worker/
    │   ├── OutboxProcessorWorker.cs ........... (Main code, see line 68)
    │   ├── Program.cs ......................... (DI configuration)
    │   ├── OutboxPayloadExtractor.cs ......... (Payload parsing)
    │   └── Outbox/
    │       ├── IOutboxBroadcaster.cs
    │       └── ApiOutboxBroadcaster.cs
    │
    └── BookingEngine.Api/
        ├── Program.cs ......................... (See line ~217)
        ├── Hubs/
        │   └── BookingsHub.cs ................. (SignalR integration)
        └── Features/Outbox/
            └── OutboxBroadcastEndpoints.cs .. (Broadcast endpoint)
```

---

## 🔗 Cross-References

### Error Diagnosis
- Database errors → See DIAGNOSIS.md "Database Connection Errors" section
- API errors → See QUICK_FIX.md error table
- DI errors → See RESPONSE_SUMMARY.md error table

### Code Locations
- Worker polling loop → `OutboxProcessorWorker.cs:68` (the error location)
- Exception handling → `OutboxProcessorWorker.cs:85-250` (catch blocks)
- API endpoint → `OutboxBroadcastEndpoints.cs:16-35`
- SignalR Hub → `BookingsHub.cs:30-130`

### Configuration
- Worker options → `Program.cs:35-37`
- HttpClient setup → `Program.cs:50-53`
- Database setup → `Program.cs:40-67`

---

## ⏱️ Time Estimates

| Task | Time | Guide |
|------|------|-------|
| Quick fix | 2-5 min | QUICK_FIX.md |
| Understand error | 5-10 min | RESPONSE_SUMMARY.md |
| Full diagnostics | 20-30 min | DIAGNOSIS.md |
| System deep-dive | 1-2 hours | All guides + code |

---

## ✅ Success Criteria

After completing any guide and applying the fix, you should see:

✅ No "Error while polling..." in Worker logs  
✅ Aspire Worker resource shows "Running" (green)  
✅ Verification test shows `processed_at_utc NOT NULL`  
✅ Database shows messages being processed regularly  
✅ Aspire logs show "Broadcasting [EventType] message"  

---

## 🆘 If You're Still Stuck

### Escalation Path
1. Run QUICK_FIX.md → Apply fix → Test
2. If still broken → Run DIAGNOSIS.md procedures → Collect logs
3. If still stuck → Enable debug logging → Re-read full DIAGNOSIS guide
4. Last resort → Run verification test + collect all info + seek help

### Information to Gather
```bash
# 1. Full Worker startup log (last 100 lines)
# From Aspire Logs → BookingEngine.Worker

# 2. Full error message (not just first line)
# Copy entire exception stack trace

# 3. System status
docker ps | grep postgres
curl -k https://localhost:7046/health

# 4. Database connectivity
PORT=$(docker ps | grep postgres | grep -oE '[0-9]{5}' | head -1)
PGPASSWORD="" psql -h 127.0.0.1 -p $PORT -U postgres -c "SELECT NOW();"

# 5. Outbox schema
PGPASSWORD="" psql -h 127.0.0.1 -p $PORT -U postgres -d bookingdb -c "\d outbox_messages"
```

---

## 🎯 Next Steps

### RIGHT NOW
1. Open: **WORKER_ERROR_RESPONSE_SUMMARY.md**
2. Read: Section "What This Error Means"
3. Follow: Section "⚡ 5-Minute Fix"

### IF QUICK FIX DOESN'T WORK
1. Open: **OUTBOX_WORKER_ERROR_DIAGNOSIS.md**
2. Follow: "Step-by-Step Diagnosis" (5 steps)
3. Use: Provided SQL queries and bash commands

### FOR FUTURE REFERENCE
1. Keep: **OUTBOX_WORKER_ERROR_QUICK_FIX.md** bookmarked
2. Use: When similar error happens again
3. Time: Only 1-2 minutes to find and fix

---

## 📖 Related Documentation

Previous documentation you may have created:
- `E2E_BOOKING_TEST_GUIDE.md` - Full E2E testing
- `TROUBLESHOOTING_E2E_FLOW.md` - E2E failures
- `E2E_QUICK_CHECKLIST.md` - Testing checklist
- `CONFIGURATION.md` - System configuration

---

## 💡 Tips

**Pro Tip 1:** The error log message itself includes the original exception. That's your diagnostic starting point.

**Pro Tip 2:** Most common fix = Restart Aspire. This fixes database/container issues.

**Pro Tip 3:** Keep the verification test script handy. Run it after every fix attempt.

**Pro Tip 4:** Worker polling takes ~1-30 seconds (configurable). Don't expect instant processing.

**Pro Tip 5:** Messages that fail 5 times or have malformed JSON are dead-lettered automatically.

---

## 📞 Contact & Support

If guides don't help:
1. Run the diagnostic collection (see "If You're Still Stuck" section)
2. Enable debug logging in `Program.cs`
3. Re-read the DIAGNOSIS guide with full logs
4. Consult source code comments in `OutboxProcessorWorker.cs`

---

## 📝 Last Updated

**Date:** November 2024  
**Version:** 1.0  
**Status:** Complete  
**Coverage:** 15+ specific error scenarios  
**Documentation Pages:** 3 guides + this index  

---

**🎉 You have everything you need to fix this issue. Let's go! 🎉**

**Start with:** `WORKER_ERROR_RESPONSE_SUMMARY.md`  
**Section:** `⚡ 5-Minute Fix`
