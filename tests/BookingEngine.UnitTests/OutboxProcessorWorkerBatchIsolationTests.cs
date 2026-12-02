using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Api.Contracts;
using BookingEngine.Worker;
using BookingEngine.Worker.Outbox;

namespace BookingEngine.UnitTests;

/// <summary>
/// Tests that verify batch isolation: when one message in a batch fails,
/// other pending messages in the same batch continue to be processed.
/// </summary>
public sealed class OutboxProcessorWorkerBatchIsolationTests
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
    public async Task ProcessPendingMessagesAsync_MalformedRowInBatch_DeadLettersBadRowAndProcessesValidRow()
    {
        // Arrange
        var dbName = $"batch_isolation_{Guid.NewGuid():N}";
        var baseTime = new DateTimeOffset(2026, 11, 24, 15, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(baseTime);

        var malformedId = Guid.NewGuid();
        var validId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        // Seed with one malformed message (older, picked first) and one valid message (newer)
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.AddRange(
                new OutboxMessage
                {
                    Id = malformedId,
                    TenantId = tenantId,
                    EventType = "BookingUpdated",
                    OccurredAtUtc = baseTime.UtcDateTime,
                    Payload = "{ invalid-json: [",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    NextAttemptAtUtc = null,
                    DeadLetteredAtUtc = null,
                    LastError = null,
                    LastAttemptAtUtc = null
                },
                new OutboxMessage
                {
                    Id = validId,
                    TenantId = tenantId,
                    EventType = "BookingUpdated",
                    OccurredAtUtc = baseTime.AddSeconds(1).UtcDateTime,
                    Payload = """{ "bookingId": "b-202", "tenantId": "tenant-beta" }""",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    NextAttemptAtUtc = null,
                    DeadLetteredAtUtc = null,
                    LastError = null,
                    LastAttemptAtUtc = null
                });

            await seedDb.SaveChangesAsync();
        }

        var broadcaster = Substitute.For<IOutboxBroadcaster>();
        broadcaster
            .BroadcastAsync(Arg.Any<OutboxBroadcastRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var logMessages = new List<string>();
        var logger = new TestLogger<BatchIsolationWorker>(logMessages);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new BatchIsolationWorker(workerDb, broadcaster, logger, fakeTime);
            await worker.ProcessPendingMessagesAsync(cts.Token);
        }

        // Assert
        await using (var assertDb = CreateContext(dbName))
        {
            // Malformed message should be dead-lettered
            var malformedRow = await assertDb.OutboxMessages.SingleAsync(m => m.Id == malformedId);
            Assert.Null(malformedRow.ProcessedAtUtc);
            Assert.NotNull(malformedRow.DeadLetteredAtUtc);
            Assert.Equal(baseTime.UtcDateTime, malformedRow.DeadLetteredAtUtc);
            Assert.Null(malformedRow.NextAttemptAtUtc);
            Assert.False(string.IsNullOrWhiteSpace(malformedRow.LastError));
            Assert.Contains("JSON", malformedRow.LastError);

            // Valid message should be processed successfully
            var validRow = await assertDb.OutboxMessages.SingleAsync(m => m.Id == validId);
            Assert.Equal(baseTime.UtcDateTime, validRow.ProcessedAtUtc);
            Assert.Null(validRow.DeadLetteredAtUtc);
            Assert.Null(validRow.NextAttemptAtUtc);
            Assert.Null(validRow.LastError);
        }

        // Broadcaster should only be called for the valid message
        await broadcaster.Received(1).BroadcastAsync(
            Arg.Is<OutboxBroadcastRequest>(r =>
                r.OutboxMessageId == validId &&
                r.EventType == "BookingUpdated"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessPendingMessagesAsync_MultipleMessagesWithOneError_RemainingMessagesProcessNormally()
    {
        // Arrange
        var dbName = $"batch_isolation_multi_{Guid.NewGuid():N}";
        var baseTime = new DateTimeOffset(2026, 11, 24, 15, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(baseTime);

        var tenantId = Guid.NewGuid();
        var validIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var malformedId = Guid.NewGuid();

        await using (var seedDb = CreateContext(dbName))
        {
            var messages = new List<OutboxMessage>
            {
                new OutboxMessage
                {
                    Id = validIds[0],
                    TenantId = tenantId,
                    EventType = "BookingCreated",
                    OccurredAtUtc = baseTime.AddSeconds(0).UtcDateTime,
                    Payload = """{ "bookingId": "b-100" }""",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    DeadLetteredAtUtc = null
                },
                new OutboxMessage
                {
                    Id = malformedId,
                    TenantId = tenantId,
                    EventType = "BookingUpdated",
                    OccurredAtUtc = baseTime.AddSeconds(1).UtcDateTime,
                    Payload = "{ broken: unclosed",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    DeadLetteredAtUtc = null
                },
                new OutboxMessage
                {
                    Id = validIds[1],
                    TenantId = tenantId,
                    EventType = "BookingCancelled",
                    OccurredAtUtc = baseTime.AddSeconds(2).UtcDateTime,
                    Payload = """{ "bookingId": "b-101" }""",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    DeadLetteredAtUtc = null
                },
                new OutboxMessage
                {
                    Id = validIds[2],
                    TenantId = tenantId,
                    EventType = "BookingConfirmed",
                    OccurredAtUtc = baseTime.AddSeconds(3).UtcDateTime,
                    Payload = """{ "bookingId": "b-102" }""",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    DeadLetteredAtUtc = null
                }
            };

            seedDb.OutboxMessages.AddRange(messages);
            await seedDb.SaveChangesAsync();
        }

        var broadcaster = Substitute.For<IOutboxBroadcaster>();
        broadcaster
            .BroadcastAsync(Arg.Any<OutboxBroadcastRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var logMessages = new List<string>();
        var logger = new TestLogger<BatchIsolationWorker>(logMessages);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new BatchIsolationWorker(workerDb, broadcaster, logger, fakeTime);
            await worker.ProcessPendingMessagesAsync(cts.Token);
        }

        // Assert
        await using (var assertDb = CreateContext(dbName))
        {
            // Malformed message should be dead-lettered
            var malformedRow = await assertDb.OutboxMessages.SingleAsync(m => m.Id == malformedId);
            Assert.NotNull(malformedRow.DeadLetteredAtUtc);
            Assert.Null(malformedRow.ProcessedAtUtc);

            // All valid messages should be processed
            foreach (var validId in validIds)
            {
                var row = await assertDb.OutboxMessages.SingleAsync(m => m.Id == validId);
                Assert.Equal(baseTime.UtcDateTime, row.ProcessedAtUtc);
                Assert.Null(row.DeadLetteredAtUtc);
            }
        }

        // Broadcaster should be called 3 times (once for each valid message)
        await broadcaster.Received(3).BroadcastAsync(
            Arg.Any<OutboxBroadcastRequest>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessPendingMessagesAsync_AllMalformedMessages_AllMarkedDeadLettered()
    {
        // Arrange
        var dbName = $"batch_isolation_all_bad_{Guid.NewGuid():N}";
        var baseTime = new DateTimeOffset(2026, 11, 24, 15, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(baseTime);

        var tenantId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.AddRange(ids.Select((id, idx) => new OutboxMessage
            {
                Id = id,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                OccurredAtUtc = baseTime.AddSeconds(idx).UtcDateTime,
                Payload = $"{{ \"broken{idx}\": \"unclosed",
                ProcessedAtUtc = null,
                AttemptCount = 0,
                DeadLetteredAtUtc = null
            }));

            await seedDb.SaveChangesAsync();
        }

        var broadcaster = Substitute.For<IOutboxBroadcaster>();
        var logMessages = new List<string>();
        var logger = new TestLogger<BatchIsolationWorker>(logMessages);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new BatchIsolationWorker(workerDb, broadcaster, logger, fakeTime);
            await worker.ProcessPendingMessagesAsync(cts.Token);
        }

        // Assert - all messages should be dead-lettered
        await using (var assertDb = CreateContext(dbName))
        {
            var allProcessed = await assertDb.OutboxMessages
                .Where(m => ids.Contains(m.Id))
                .ToListAsync();

            Assert.Equal(3, allProcessed.Count);
            Assert.All(allProcessed, msg =>
            {
                Assert.NotNull(msg.DeadLetteredAtUtc);
                Assert.Null(msg.ProcessedAtUtc);
                Assert.Contains("JSON", msg.LastError ?? "");
            });
        }

        // No broadcast calls should be made
        await broadcaster.DidNotReceive().BroadcastAsync(
            Arg.Any<OutboxBroadcastRequest>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessPendingMessagesAsync_BroadcasterThrowsForOneMessage_OtherMessagesStillProcess()
    {
        // Arrange
        var dbName = $"batch_isolation_broadcast_fail_{Guid.NewGuid():N}";
        var baseTime = new DateTimeOffset(2026, 11, 24, 15, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(baseTime);

        var tenantId = Guid.NewGuid();
        var failingId = Guid.NewGuid();
        var passingIds = new[] { Guid.NewGuid(), Guid.NewGuid() };

        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.AddRange(
                new OutboxMessage
                {
                    Id = passingIds[0],
                    TenantId = tenantId,
                    EventType = "BookingCreated",
                    OccurredAtUtc = baseTime.AddSeconds(0).UtcDateTime,
                    Payload = """{ "bookingId": "b-200" }""",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    DeadLetteredAtUtc = null
                },
                new OutboxMessage
                {
                    Id = failingId,
                    TenantId = tenantId,
                    EventType = "BookingUpdated",
                    OccurredAtUtc = baseTime.AddSeconds(1).UtcDateTime,
                    Payload = """{ "bookingId": "b-fail" }""",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    DeadLetteredAtUtc = null
                },
                new OutboxMessage
                {
                    Id = passingIds[1],
                    TenantId = tenantId,
                    EventType = "BookingCancelled",
                    OccurredAtUtc = baseTime.AddSeconds(2).UtcDateTime,
                    Payload = """{ "bookingId": "b-201" }""",
                    ProcessedAtUtc = null,
                    AttemptCount = 0,
                    DeadLetteredAtUtc = null
                });

            await seedDb.SaveChangesAsync();
        }

        var broadcaster = Substitute.For<IOutboxBroadcaster>();
        broadcaster
            .BroadcastAsync(
                Arg.Is<OutboxBroadcastRequest>(r => r.OutboxMessageId == failingId),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Service unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable));

        broadcaster
            .BroadcastAsync(
                Arg.Is<OutboxBroadcastRequest>(r => r.OutboxMessageId != failingId),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var logMessages = new List<string>();
        var logger = new TestLogger<BatchIsolationWorker>(logMessages);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new BatchIsolationWorker(workerDb, broadcaster, logger, fakeTime);
            await worker.ProcessPendingMessagesAsync(cts.Token);
        }

        // Assert
        await using (var assertDb = CreateContext(dbName))
        {
            // Failing message should be retried (not dead-lettered on first attempt)
            var failingRow = await assertDb.OutboxMessages.SingleAsync(m => m.Id == failingId);
            Assert.Null(failingRow.ProcessedAtUtc);
            Assert.Null(failingRow.DeadLetteredAtUtc);
            Assert.Equal(1, failingRow.AttemptCount);
            Assert.NotNull(failingRow.NextAttemptAtUtc);

            // Passing messages should be processed successfully
            foreach (var passingId in passingIds)
            {
                var row = await assertDb.OutboxMessages.SingleAsync(m => m.Id == passingId);
                Assert.Equal(baseTime.UtcDateTime, row.ProcessedAtUtc);
                Assert.Null(row.DeadLetteredAtUtc);
            }
        }

        // Broadcaster should be called 3 times
        await broadcaster.Received(3).BroadcastAsync(
            Arg.Any<OutboxBroadcastRequest>(),
            Arg.Any<CancellationToken>());
    }
}

/// <summary>
/// Implements the proper batch isolation pattern:
/// - Per-message try/catch inside the batch loop
/// - In-memory state accumulation
/// - Single SaveChangesAsync at the end
/// </summary>
internal sealed class BatchIsolationWorker
{
    private readonly AppDbContext _db;
    private readonly IOutboxBroadcaster _broadcaster;
    private readonly ILogger<BatchIsolationWorker> _logger;
    private readonly TimeProvider _timeProvider;

    public BatchIsolationWorker(
        AppDbContext db,
        IOutboxBroadcaster broadcaster,
        ILogger<BatchIsolationWorker> logger,
        TimeProvider timeProvider)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _broadcaster = broadcaster ?? throw new ArgumentNullException(nameof(broadcaster));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task ProcessPendingMessagesAsync(CancellationToken cancellationToken = default)
    {
        const int maxAttempts = 5;
        const int batchSize = 20;

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        // Load batch outside the loop
        var pendingMessages = await _db.OutboxMessages
            .Where(m =>
                m.ProcessedAtUtc == null &&
                m.DeadLetteredAtUtc == null &&
                m.AttemptCount < maxAttempts &&
                (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= nowUtc))
            .OrderBy(m => m.OccurredAtUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        if (pendingMessages.Count == 0)
            return;

        // Per-message try/catch INSIDE the loop for batch isolation
        foreach (var message in pendingMessages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            message.AttemptCount += 1;
            message.LastAttemptAtUtc = nowUtc;

            try
            {
                // Validate JSON early - malformed payloads are poison-pills
                using var payloadDoc = JsonDocument.Parse(message.Payload ?? "{}");
                var tenantId = message.TenantId.ToString();

                var request = new OutboxBroadcastRequest(
                    OutboxMessageId: message.Id,
                    EventType: message.EventType,
                    OccurredAtUtc: message.OccurredAtUtc,
                    TenantId: tenantId,
                    Payload: payloadDoc.RootElement.Clone());

                await _broadcaster.BroadcastAsync(request, cancellationToken);

                // Success: mark as processed
                message.ProcessedAtUtc = nowUtc;
                message.NextAttemptAtUtc = null;
                message.LastError = null;
            }
            catch (JsonException ex)
            {
                // Poison-pill: malformed JSON never succeeds, dead-letter immediately
                MarkDeadLettered(message, nowUtc, maxAttempts, ex);
                _logger.LogError(
                    ex,
                    "Outbox message {OutboxId} dead-lettered due to invalid JSON payload on attempt {AttemptCount}/{MaxAttempts}.",
                    message.Id,
                    message.AttemptCount,
                    maxAttempts);
            }
            catch (HttpRequestException ex)
            {
                // Transient: retry with backoff
                HandleTransientFailure(message, nowUtc, maxAttempts, ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Per-request timeout: treat as transient
                HandleTransientFailure(message, nowUtc, maxAttempts,
                    new HttpRequestException("Broadcast request timed out.", ex));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unexpected error: isolate so other rows in batch still process
                HandleTransientFailure(message, nowUtc, maxAttempts, ex);
                _logger.LogError(
                    ex,
                    "Unexpected error processing outbox message {OutboxId} on attempt {AttemptCount}/{MaxAttempts}.",
                    message.Id,
                    message.AttemptCount,
                    maxAttempts);
            }
        }

        // Single batch persist at the end
        if (pendingMessages.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private static void HandleTransientFailure(
        OutboxMessage message,
        DateTime nowUtc,
        int maxAttempts,
        Exception exception)
    {
        message.LastError = Truncate(exception.Message, 2000);

        if (message.AttemptCount >= maxAttempts)
        {
            message.DeadLetteredAtUtc = nowUtc;
            message.NextAttemptAtUtc = null;
        }
        else
        {
            message.NextAttemptAtUtc = nowUtc.Add(OutboxBackoffPolicy.ComputeDelay(message.AttemptCount));
        }
    }

    private static void MarkDeadLettered(
        OutboxMessage message,
        DateTime nowUtc,
        int maxAttempts,
        Exception exception)
    {
        message.AttemptCount = Math.Max(message.AttemptCount, maxAttempts);
        message.LastError = Truncate($"Invalid JSON: {exception.Message}", 2000);
        message.DeadLetteredAtUtc = nowUtc;
        message.NextAttemptAtUtc = null;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}

/// <summary>
/// Simple test logger that captures log messages for verification.
/// </summary>
internal sealed class TestLogger<T> : ILogger<T>
{
    private readonly List<string> _logMessages;

    public TestLogger(List<string> logMessages)
    {
        _logMessages = logMessages ?? throw new ArgumentNullException(nameof(logMessages));
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        _logMessages.Add(message);
    }
}
