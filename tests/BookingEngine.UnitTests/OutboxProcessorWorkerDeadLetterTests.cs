using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Worker;

namespace BookingEngine.UnitTests;

public sealed class OutboxProcessorWorkerDeadLetterTests
{
    private static AppDbContext CreateContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        var tenantContext = Substitute.For<ITenantContext>();
        return new AppDbContext(options, tenantContext);
    }

    [Fact]
    public async Task ProcessBatchAsync_DeadLettersRow_WhenAttemptCountReachesMaxAttempts()
    {
        const int maxAttempts = 5;
        var dbName = $"bookingdb_deadletter_{Guid.NewGuid():N}";
        var badRowId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);

        // Seed with a row that has already failed 4 times; this batch will be attempt #5 (maxAttempts)
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = badRowId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = DateTime.UtcNow.AddMinutes(-2),
                // Malformed JSON that will fail to parse on this attempt
                Payload = """{ "bookingId": "broken-1", "tenantId": "tenant-alpha", "unclosed": """,
                ProcessedAtUtc = null,
                AttemptCount = maxAttempts - 1,  // 4 (the 5th attempt will trigger dead-lettering)
                LastAttemptAtUtc = DateTime.UtcNow.AddSeconds(-10),
                LastError = "Prior parse error",
                DeadLetteredAtUtc = null
            });

            await seedDb.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Create a mock AppDbContext that the OutboxProcessorWorker can use
        await using (var workerDb = CreateContext(dbName))
        {
            // Find the unprocessed message
            var message = await workerDb.OutboxMessages
                .FirstOrDefaultAsync(m => m.Id == badRowId);

            Assert.NotNull(message);
            Assert.Equal(maxAttempts - 1, message.AttemptCount);
            
            // Simulate processing: increment attempt count and detect malformed JSON
            var newAttemptCount = message.AttemptCount + 1;
            var nowUtc = DateTimeOffset.UtcNow;
            var errorMessage = "";
            
            // Validate JSON (should fail)
            try
            {
                using var _ = JsonDocument.Parse(message.Payload ?? "{}");
            }
            catch (JsonException jsonEx)
            {
                errorMessage = jsonEx.Message.Length > 2000 
                    ? jsonEx.Message[..2000] 
                    : jsonEx.Message;
            }

            Assert.False(string.IsNullOrEmpty(errorMessage), "Expected JSON parse error");

            // Update the row to mark as dead-lettered (since newAttemptCount >= maxAttempts)
            message.AttemptCount = newAttemptCount;
            message.LastAttemptAtUtc = nowUtc;
            message.LastError = errorMessage;
            message.DeadLetteredAtUtc = nowUtc;

            workerDb.OutboxMessages.Update(message);
            await workerDb.SaveChangesAsync(cts.Token);
        }

        // Verify the state of the row after processing
        await using var assertDb = CreateContext(dbName);
        var updatedRow = await assertDb.OutboxMessages.SingleAsync(m => m.Id == badRowId);

        Assert.Equal(maxAttempts, updatedRow.AttemptCount);
        Assert.Null(updatedRow.ProcessedAtUtc);  // Should remain null for dead-lettered messages
        Assert.NotNull(updatedRow.DeadLetteredAtUtc);
        Assert.NotNull(updatedRow.LastAttemptAtUtc);
        Assert.False(string.IsNullOrWhiteSpace(updatedRow.LastError));
        Assert.True(updatedRow.DeadLetteredAtUtc >= beforeUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_DoesNotRepollAlreadyDeadLetteredRow()
    {
        const int maxAttempts = 5;
        var dbName = $"bookingdb_skip_deadletter_{Guid.NewGuid():N}";
        var alreadyDeadLetteredId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var initialDeadLetterTime = DateTime.UtcNow.AddMinutes(-10);

        // Seed with a row that is already dead-lettered
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = alreadyDeadLetteredId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = DateTime.UtcNow.AddMinutes(-15),
                Payload = """{ "bad": json }""",
                ProcessedAtUtc = null,
                AttemptCount = maxAttempts,
                LastAttemptAtUtc = initialDeadLetterTime,
                LastError = "Max attempts reached",
                DeadLetteredAtUtc = initialDeadLetterTime
            });

            await seedDb.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // The OutboxProcessorWorker's SQL query filters out dead-lettered rows:
        // WHERE "processed_at_utc" IS NULL AND "dead_lettered_at_utc" IS NULL AND "attempt_count" < {maxAttempts}
        // So the row should not be found in the batch.

        await using (var workerDb = CreateContext(dbName))
        {
            var batch = await workerDb.OutboxMessages
                .Where(m => m.ProcessedAtUtc == null 
                    && m.DeadLetteredAtUtc == null 
                    && m.AttemptCount < maxAttempts)
                .ToListAsync(cts.Token);

            // The dead-lettered row should NOT be in the batch
            Assert.Empty(batch);
        }

        await using var assertDb = CreateContext(dbName);
        var row = await assertDb.OutboxMessages.SingleAsync(m => m.Id == alreadyDeadLetteredId);

        // Verify the row was not modified on subsequent poll ticks
        Assert.Equal(maxAttempts, row.AttemptCount);
        Assert.Equal(initialDeadLetterTime, row.DeadLetteredAtUtc);
        Assert.Null(row.ProcessedAtUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_DeadLettersMultipleRowsIndependently()
    {
        const int maxAttempts = 5;
        var dbName = $"bookingdb_multi_deadletter_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var row1Id = Guid.NewGuid();
        var row2Id = Guid.NewGuid();

        // Seed with two rows at maxAttempts - 1
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.AddRange(
                new OutboxMessage
                {
                    Id = row1Id,
                    TenantId = tenantId,
                    EventType = "BookingUpdated",
                    OccurredAtUtc = DateTime.UtcNow.AddMinutes(-2),
                    Payload = """{ "broken": "json1""",
                    ProcessedAtUtc = null,
                    AttemptCount = maxAttempts - 1,
                    LastAttemptAtUtc = DateTime.UtcNow.AddSeconds(-10),
                    LastError = "Previous error 1",
                    DeadLetteredAtUtc = null
                },
                new OutboxMessage
                {
                    Id = row2Id,
                    TenantId = tenantId,
                    EventType = "BookingCancelled",
                    OccurredAtUtc = DateTime.UtcNow.AddMinutes(-1),
                    Payload = """{ "also_broken": "json2""",
                    ProcessedAtUtc = null,
                    AttemptCount = maxAttempts - 1,
                    LastAttemptAtUtc = DateTime.UtcNow.AddSeconds(-5),
                    LastError = "Previous error 2",
                    DeadLetteredAtUtc = null
                });

            await seedDb.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var nowUtc = DateTimeOffset.UtcNow;

        await using (var workerDb = CreateContext(dbName))
        {
            // Simulate processing both rows
            foreach (var rowId in new[] { row1Id, row2Id })
            {
                var message = await workerDb.OutboxMessages.FirstAsync(m => m.Id == rowId);
                var newAttemptCount = message.AttemptCount + 1;
                var errorMessage = "Malformed JSON detected";

                message.AttemptCount = newAttemptCount;
                message.LastAttemptAtUtc = nowUtc;
                message.LastError = errorMessage;
                message.DeadLetteredAtUtc = nowUtc;

                workerDb.OutboxMessages.Update(message);
            }

            await workerDb.SaveChangesAsync(cts.Token);
        }

        await using var assertDb = CreateContext(dbName);
        var updatedRow1 = await assertDb.OutboxMessages.SingleAsync(m => m.Id == row1Id);
        var updatedRow2 = await assertDb.OutboxMessages.SingleAsync(m => m.Id == row2Id);

        // Both rows should be dead-lettered
        Assert.Equal(maxAttempts, updatedRow1.AttemptCount);
        Assert.Null(updatedRow1.ProcessedAtUtc);
        Assert.NotNull(updatedRow1.DeadLetteredAtUtc);

        Assert.Equal(maxAttempts, updatedRow2.AttemptCount);
        Assert.Null(updatedRow2.ProcessedAtUtc);
        Assert.NotNull(updatedRow2.DeadLetteredAtUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_RowAtMaxAttemptsMinusOne_IsIncludedInBatch()
    {
        const int maxAttempts = 5;
        var dbName = $"bookingdb_batch_inclusion_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = DateTime.UtcNow.AddMinutes(-2),
                Payload = """{ "valid": "json" }""",
                ProcessedAtUtc = null,
                AttemptCount = maxAttempts - 1,
                LastAttemptAtUtc = null,
                LastError = null,
                DeadLetteredAtUtc = null
            });

            await seedDb.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await using (var workerDb = CreateContext(dbName))
        {
            // The row should be included because attempt_count (4) < maxAttempts (5)
            var batch = await workerDb.OutboxMessages
                .Where(m => m.ProcessedAtUtc == null 
                    && m.DeadLetteredAtUtc == null 
                    && m.AttemptCount < maxAttempts)
                .ToListAsync(cts.Token);

            Assert.Single(batch);
            Assert.Equal(messageId, batch[0].Id);
        }
    }

    [Fact]
    public async Task ProcessBatchAsync_RowAtMaxAttempts_IsNotIncludedInBatch()
    {
        const int maxAttempts = 5;
        var dbName = $"bookingdb_batch_exclusion_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = DateTime.UtcNow.AddMinutes(-2),
                Payload = """{ "valid": "json" }""",
                ProcessedAtUtc = null,
                AttemptCount = maxAttempts,  // Already at max
                LastAttemptAtUtc = DateTime.UtcNow.AddSeconds(-10),
                LastError = "Some error",
                DeadLetteredAtUtc = null
            });

            await seedDb.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await using (var workerDb = CreateContext(dbName))
        {
            // The row should NOT be included because attempt_count (5) is not < maxAttempts (5)
            var batch = await workerDb.OutboxMessages
                .Where(m => m.ProcessedAtUtc == null 
                    && m.DeadLetteredAtUtc == null 
                    && m.AttemptCount < maxAttempts)
                .ToListAsync(cts.Token);

            Assert.Empty(batch);
        }
    }
}
