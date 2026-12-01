# 🚀 Outbox Backoff Verification: START HERE

Welcome! You've been given everything you need to verify the outbox backoff and retry mechanism in BookingEngine.

## ⏱️ Choose Your Path

### 🏃 I Have 5 Minutes (Quick Test)
**→ Open:** [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)
- 10-step checklist format
- Estimated time: 5-10 minutes
- Uses pre-written SQL queries
- Quick pass/fail criteria

### 🚶 I Have 15-20 Minutes (Standard Verification)
**→ Read:** [`OUTBOX_BACKOFF_VERIFICATION_README.md`](./OUTBOX_BACKOFF_VERIFICATION_README.md) (5 min)  
**→ Follow:** [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md) (10 min)  
**→ Use:** [`OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql) for SQL queries

### 📚 I Have 30+ Minutes (Deep Understanding)
**→ Read:** [`OUTBOX_BACKOFF_VERIFICATION_README.md`](./OUTBOX_BACKOFF_VERIFICATION_README.md) (10 min)  
**→ Study:** [`OUTBOX_BACKOFF_VISUAL_GUIDE.md`](./OUTBOX_BACKOFF_VISUAL_GUIDE.md) (10 min)  
**→ Follow:** [`OUTBOX_BACKOFF_VERIFICATION_STEPS.md`](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md) (15 min)  
**→ Confirm:** [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md) (5 min)

---

## 📂 What You Have

### 🎯 Core Verification Documents
1. **[OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)** ← **START HERE for quick test**
   - 10-step checklist with ✅/❌ criteria
   - Expected results for each step
   - Quick reference table

2. **[OUTBOX_BACKOFF_VERIFICATION_STEPS.md](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)** ← **START HERE for deep learning**
   - Detailed explanation of each step
   - "What to do", "Expected Result", "Why it works"
   - Troubleshooting section

3. **[OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)** ← **Copy-paste SQL queries**
   - 12 pre-written queries
   - Organized by verification stage
   - Ready to run in your SQL tool

### 📊 Supporting Documents
4. **[OUTBOX_BACKOFF_VISUAL_GUIDE.md](./OUTBOX_BACKOFF_VISUAL_GUIDE.md)**
   - Timeline diagrams
   - Database state machine
   - Expected vs. actual outputs
   - Troubleshooting flowchart

5. **[OUTBOX_BACKOFF_VERIFICATION_README.md](./OUTBOX_BACKOFF_VERIFICATION_README.md)**
   - Overview and reference
   - Implementation details
   - Success criteria
   - Testing scenarios

6. **[OUTBOX_BACKOFF_TESTING_UTILITIES.md](./OUTBOX_BACKOFF_TESTING_UTILITIES.md)**
   - Test data templates
   - Monitoring queries
   - Cleanup scripts
   - Performance utilities

7. **[OUTBOX_BACKOFF_DOCUMENTATION_INDEX.md](./OUTBOX_BACKOFF_DOCUMENTATION_INDEX.md)**
   - Master index
   - Navigation by role
   - Document cross-references

---

## ✅ The Quick Version

### What You'll Do (5 steps)
1. **Start services**: postgres, worker, api all running
2. **Stop the API**: Trigger broadcast failures
3. **Observe backoff**: Watch attempt count and delay increase
4. **Confirm dead-lettering**: After 5 attempts, message is quarantined
5. **Restart API**: Message auto-recovers (or stays dead-lettered)

### What You'll Verify
✅ Backoff increments: 2s → 4s → 8s → 16s → 32s  
✅ Attempt counter: 0 → 1 → 2 → 3 → 4 → 5  
✅ Backoff window: Message not retried until timer expires  
✅ Dead-lettering: After 5 attempts, never retried  
✅ Recovery: Non-dead-lettered messages auto-retry when API is back  

### Success Criteria
✅ All 10 checklist items pass  
✅ SQL queries show expected values  
✅ Worker logs show progression  
✅ Timestamps are consistent (UTC)  
**→ Backoff mechanism works correctly! 🎉**

---

## 🎓 By Role

### QA/Testers
📋 Use: [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)  
🔍 Queries: [`OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql)  
📊 Outputs: [`OUTBOX_BACKOFF_VISUAL_GUIDE.md`](./OUTBOX_BACKOFF_VISUAL_GUIDE.md)  
⏱️ Time: ~15 minutes

### Developers
📖 Overview: [`OUTBOX_BACKOFF_VERIFICATION_README.md`](./OUTBOX_BACKOFF_VERIFICATION_README.md)  
📚 Details: [`OUTBOX_BACKOFF_VERIFICATION_STEPS.md`](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md)  
🛠️ Tools: [`OUTBOX_BACKOFF_TESTING_UTILITIES.md`](./OUTBOX_BACKOFF_TESTING_UTILITIES.md)  
⏱️ Time: ~45 minutes

### DevOps/SRE
📖 Overview: [`OUTBOX_BACKOFF_VERIFICATION_README.md`](./OUTBOX_BACKOFF_VERIFICATION_README.md)  
🛠️ Monitoring: [`OUTBOX_BACKOFF_TESTING_UTILITIES.md`](./OUTBOX_BACKOFF_TESTING_UTILITIES.md)  
📊 Performance: [`OUTBOX_BACKOFF_VISUAL_GUIDE.md`](./OUTBOX_BACKOFF_VISUAL_GUIDE.md)  
⏱️ Time: ~20 minutes

### Project Managers
📖 Overview: [`OUTBOX_BACKOFF_VERIFICATION_README.md`](./OUTBOX_BACKOFF_VERIFICATION_README.md)  
✅ Checklist: [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md)  
⏱️ Time: ~5 minutes

---

## 🔧 Technical Details

### Backoff Algorithm
```
Attempt 1: 2^1 = 2 seconds
Attempt 2: 2^2 = 4 seconds
Attempt 3: 2^3 = 8 seconds
Attempt 4: 2^4 = 16 seconds
Attempt 5: 2^5 = 32 seconds
Attempt 6+: Capped at 60 seconds (but won't reach, dead-lettered at 5)
```

### Implementation
- **Worker**: `src/BookingEngine.Worker/OutboxProcessorWorker.cs`
- **Policy**: `src/BookingEngine.Worker/OutboxBackoffPolicy.cs`
- **Migration**: `src/BookingEngine.Api/Migrations/20261124134943_AddOutboxBackoff.cs`

### Database
- **Table**: `outbox_messages`
- **New columns**: `attempt_count`, `last_attempt_at_utc`, `next_attempt_at_utc`, `dead_lettered_at_utc`, `last_error`
- **All times**: Stored and queried as UTC

---

## 🚨 If Something Goes Wrong

1. **Check the troubleshooting flowchart:**
   → [`OUTBOX_BACKOFF_VISUAL_GUIDE.md`](./OUTBOX_BACKOFF_VISUAL_GUIDE.md) - "Troubleshooting Flow Chart"

2. **Run diagnostic queries:**
   → [`OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql) - "Live Monitoring Queries"

3. **Review expected outputs:**
   → [`OUTBOX_BACKOFF_VISUAL_GUIDE.md`](./OUTBOX_BACKOFF_VISUAL_GUIDE.md) - "Expected vs. Actual"

4. **Check quick fixes:**
   → [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md) - "Quick Failure Resolution"

---

## 📞 Quick Reference

| I Want To... | File to Open |
|---|---|
| **Get started quickly** | [`OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md`](./OUTBOX_BACKOFF_VERIFICATION_CHECKLIST.md) |
| **Understand the system** | [`OUTBOX_BACKOFF_VERIFICATION_STEPS.md`](./OUTBOX_BACKOFF_VERIFICATION_STEPS.md) |
| **See timelines & diagrams** | [`OUTBOX_BACKOFF_VISUAL_GUIDE.md`](./OUTBOX_BACKOFF_VISUAL_GUIDE.md) |
| **Copy SQL queries** | [`OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql`](../OUTBOX_BACKOFF_VERIFICATION_SCRIPT.sql) |
| **Set up monitoring** | [`OUTBOX_BACKOFF_TESTING_UTILITIES.md`](./OUTBOX_BACKOFF_TESTING_UTILITIES.md) |
| **Get the overview** | [`OUTBOX_BACKOFF_VERIFICATION_README.md`](./OUTBOX_BACKOFF_VERIFICATION_README.md) |
| **Navigate all docs** | [`OUTBOX_BACKOFF_DOCUMENTATION_INDEX.md`](./OUTBOX_BACKOFF_DOCUMENTATION_INDEX.md) |

---

## ✨ You're Ready!

Everything you need is here. Pick your path above and begin.

**Questions?** Each document has detailed explanations, examples, and troubleshooting guides.

**Let's verify! 🚀**

---

**Documentation Version:** 1.0  
**Created:** 2026-11-24  
**Status:** Complete & Ready to Use ✅
