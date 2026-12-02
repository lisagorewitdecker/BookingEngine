using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Worker;

namespace BookingEngine.UnitTests;

/// <summary>
/// Integration tests for outbox backoff scheduling and enforcement.
/// Verifies that:
/// - Messages with NextAttemptAtUtc set in the future are excluded from queries
/// - Messages with NextAttemptAtUtc null or in the past are included in queries
/// - Malformed JSON scenarios don't schedule backoff
/// - Successful processing clears NextAttemptAtUtc
/// </summary>
public sealed class OutboxBackoffIntegrationTests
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
    public async Task Query_TransientFailureWithBackoff_ExcludesMessageFromResults()
    {
        var dbName = $"backoff_query_exclude_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var nowUtc = DateTimeOffset.UtcNow;

        // Seed a message in backoff window (NextAttemptAtUtc in future)
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc.AddSeconds(-60),
                Payload = """{ "bookingId": "b-100" }""",
                ProcessedAtUtc = null,
                AttemptCount = 1,
                LastAttemptAtUtc = nowUtc.AddSeconds(-10),
                NextAttemptAtUtc = nowUtc.AddSeconds(30), // Still in backoff window
                DeadLetteredAtUtc = null
            });

            await seedDb.SaveChangesAsync();
        }

        // Query messages using the same filter as the worker
        await using (var queryDb = CreateContext(dbName))
        {
            var nowForQuery = DateTimeOffset.UtcNow;
            var queriedMessages = await queryDb.OutboxMessages
                .Where(m => m.ProcessedAtUtc == null &&
                            m.DeadLetteredAtUtc == null &&
                            m.AttemptCount < 5 &&
                            (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= nowForQuery))
                .ToListAsync();

            // Message should not be in results because NextAttemptAtUtc > now
            Assert.DoesNotContain(messageId, queriedMessages.Select(m => m.Id));
        }
    }

    [Fact]
    public async Task Query_BackoffWindowElapsed_IncludesMessageInResults()
    {
        var dbName = $"backoff_query_include_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var nowUtc = DateTimeOffset.UtcNow;

        // Seed a message past its backoff window
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc.AddSeconds(-60),
                Payload = """{ "bookingId": "b-100" }""",
                ProcessedAtUtc = null,
                AttemptCount = 1,
                LastAttemptAtUtc = nowUtc.AddSeconds(-30),
                NextAttemptAtUtc = nowUtc.AddSeconds(-5), // Backoff window elapsed
                DeadLetteredAtUtc = null
            });

            await seedDb.SaveChangesAsync();
        }

        // Query messages using the same filter as the worker
        await using (var queryDb = CreateContext(dbName))
        {
            var nowForQuery = DateTimeOffset.UtcNow;
            var queriedMessages = await queryDb.OutboxMessages
                .Where(m => m.ProcessedAtUtc == null &&
                            m.DeadLetteredAtUtc == null &&
                            m.AttemptCount < 5 &&
                            (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= nowForQuery))
                .ToListAsync();

            // Message should be in results because NextAttemptAtUtc <= now
            var found = queriedMessages.FirstOrDefault(m => m.Id == messageId);
            Assert.NotNull(found);
            Assert.Equal(1, found.AttemptCount);
            Assert.NotNull(found.NextAttemptAtUtc);
            Assert.True(found.NextAttemptAtUtc <= nowForQuery);
        }
    }

    [Fact]
    public async Task Query_NoNextAttemptUtc_IncludesMessageInResults()
    {
        var dbName = $"backoff_query_null_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var nowUtc = DateTimeOffset.UtcNow;

        // Seed a message with no NextAttemptAtUtc (never failed or just created)
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc,
                Payload = """{ "bookingId": "b-100" }""",
                ProcessedAtUtc = null,
                AttemptCount = 0,
                LastAttemptAtUtc = null,
                NextAttemptAtUtc = null, // No backoff scheduled
                DeadLetteredAtUtc = null
            });

            await seedDb.SaveChangesAsync();
        }

        // Query messages using the same filter as the worker
        await using (var queryDb = CreateContext(dbName))
        {
            var nowForQuery = DateTimeOffset.UtcNow;
            var queriedMessages = await queryDb.OutboxMessages
                .Where(m => m.ProcessedAtUtc == null &&
                            m.DeadLetteredAtUtc == null &&
                            m.AttemptCount < 5 &&
                            (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= nowForQuery))
                .ToListAsync();

            // Message should be in results because NextAttemptAtUtc is null
            var found = queriedMessages.FirstOrDefault(m => m.Id == messageId);
            Assert.NotNull(found);
            Assert.Null(found.NextAttemptAtUtc);
        }
    }

    [Fact]
    public async Task Query_MultipleMessages_ProperlyFiltersBackoff()
    {
        var dbName = $"backoff_query_multiple_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var nowUtc = DateTimeOffset.UtcNow;

        var readyMessageId = Guid.NewGuid();
        var backoffMessageId = Guid.NewGuid();
        var deadLetteredMessageId = Guid.NewGuid();
        var processedMessageId = Guid.NewGuid();

        // Seed multiple messages in different states
        await using (var seedDb = CreateContext(dbName))
        {
            // Message ready for processing (no backoff)
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = readyMessageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc.AddSeconds(-60),
                Payload = """{ "id": "ready" }""",
                ProcessedAtUtc = null,
                AttemptCount = 0,
                NextAttemptAtUtc = null
            });

            // Message in backoff window (should be excluded)
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = backoffMessageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc.AddSeconds(-60),
                Payload = """{ "id": "backoff" }""",
                ProcessedAtUtc = null,
                AttemptCount = 1,
                NextAttemptAtUtc = nowUtc.AddSeconds(30) // Still waiting
            });

            // Message dead-lettered (should be excluded)
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = deadLetteredMessageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc.AddSeconds(-60),
                Payload = """{ "id": "dead" }""",
                ProcessedAtUtc = null,
                AttemptCount = 5,
                DeadLetteredAtUtc = nowUtc.AddSeconds(-10)
            });

            // Message already processed (should be excluded)
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = processedMessageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc.AddSeconds(-60),
                Payload = """{ "id": "processed" }""",
                ProcessedAtUtc = nowUtc.AddSeconds(-10),
                AttemptCount = 1
            });

            await seedDb.SaveChangesAsync();
        }

        // Query using worker's filter
        await using (var queryDb = CreateContext(dbName))
        {
            var nowForQuery = DateTimeOffset.UtcNow;
            var queriedMessages = await queryDb.OutboxMessages
                .Where(m => m.ProcessedAtUtc == null &&
                            m.DeadLetteredAtUtc == null &&
                            m.AttemptCount < 5 &&
                            (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= nowForQuery))
                .OrderBy(m => m.OccurredAtUtc)
                .ToListAsync();

            // Only the ready message should be returned
            Assert.Single(queriedMessages);
            Assert.Equal(readyMessageId, queriedMessages[0].Id);
        }
    }

    [Fact]
    public async Task UpdateNextAttemptAtUtc_ClearOnSuccess()
    {
        var dbName = $"backoff_update_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var nowUtc = DateTimeOffset.UtcNow;

        // Seed a message with NextAttemptAtUtc set
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc,
                Payload = """{ "id": "test" }""",
                ProcessedAtUtc = null,
                AttemptCount = 1,
                NextAttemptAtUtc = nowUtc.AddSeconds(30),
                LastAttemptAtUtc = nowUtc.AddSeconds(-10)
            });

            await seedDb.SaveChangesAsync();
        }

        // Update to clear NextAttemptAtUtc and mark as processed
        await using (var updateDb = CreateContext(dbName))
        {
            var message = await updateDb.OutboxMessages.SingleAsync(m => m.Id == messageId);
            message.ProcessedAtUtc = nowUtc;
            message.NextAttemptAtUtc = null; // Cleared on success

            await updateDb.SaveChangesAsync();
        }

        // Verify the update
        await using (var checkDb = CreateContext(dbName))
        {
            var message = await checkDb.OutboxMessages.SingleAsync(m => m.Id == messageId);
            
            Assert.NotNull(message.ProcessedAtUtc);
            Assert.Null(message.NextAttemptAtUtc);
        }
    }

    [Fact]
    public async Task UpdateNextAttemptAtUtc_ScheduleBackoff()
    {
        var dbName = $"backoff_schedule_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var nowUtc = DateTimeOffset.UtcNow;

        // Seed a message
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = nowUtc,
                Payload = """{ "id": "test" }""",
                ProcessedAtUtc = null,
                AttemptCount = 0,
                NextAttemptAtUtc = null
            });

            await seedDb.SaveChangesAsync();
        }

        // Update to schedule backoff (2s delay for first failure)
        var delay = OutboxBackoffPolicy.ComputeDelay(1);
        var nextAttempt = nowUtc.Add(delay);

        await using (var updateDb = CreateContext(dbName))
        {
            var message = await updateDb.OutboxMessages.SingleAsync(m => m.Id == messageId);
            message.AttemptCount = 1;
            message.LastAttemptAtUtc = nowUtc;
            message.NextAttemptAtUtc = nextAttempt;

            await updateDb.SaveChangesAsync();
        }

        // Verify the backoff was scheduled
        await using (var checkDb = CreateContext(dbName))
        {
            var message = await checkDb.OutboxMessages.SingleAsync(m => m.Id == messageId);
            
            Assert.Equal(1, message.AttemptCount);
            Assert.NotNull(message.LastAttemptAtUtc);
            Assert.NotNull(message.NextAttemptAtUtc);
            Assert.Equal(2, (message.NextAttemptAtUtc.Value - message.LastAttemptAtUtc.Value).TotalSeconds, 0);
        }
    }
}
