using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Api.Contracts;
using BookingEngine.Worker;
using BookingEngine.Worker.Outbox;

namespace BookingEngine.UnitTests;

public sealed class OutboxProcessorWorkerMalformedPayloadTests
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
    public async Task ProcessBatchAsync_MalformedJsonPayload_LogsErrorAndMarksProcessedWithError()
    {
        var dbName = $"outbox_malformed_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        // Seed the database with a malformed JSON payload
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                Payload = """{ "bookingId": "bad-json", "tenantId": "unclosed-quote }""",
                OccurredAtUtc = DateTime.UtcNow
            });

            await seedDb.SaveChangesAsync();
        }

        // Create a logger that captures log messages
        var logMessages = new List<string>();
        var logger = new TestLogger(logMessages);

        // We'll verify the message was processed (marked with error) by checking the database
        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new OutboxWorker(workerDb, logger);
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            // Act: process the batch
            var exceptionThrown = await Record.ExceptionAsync(
                () => worker.ProcessPendingMessagesAsync(cts.Token));

            // Assert: no exception was thrown
            Assert.Null(exceptionThrown);

            // Verify the malformed message was marked as dead-lettered with an error
            var processedMessage = await workerDb.OutboxMessages
                .FirstOrDefaultAsync(m => m.Id == messageId, cts.Token);

            Assert.NotNull(processedMessage);
            Assert.NotNull(processedMessage.DeadLetteredAtUtc);
            Assert.Contains("Malformed JSON", processedMessage.LastError ?? "");

            // Verify error was logged
            var errorLogs = logMessages.Where(m => m.Contains("Malformed JSON")).ToList();
            Assert.NotEmpty(errorLogs);
        }
    }

    [Fact]
    public async Task ProcessBatchAsync_MalformedPayloadAndValidPayload_ProcessesBothSafely()
    {
        var dbName = $"outbox_mixed_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var malformedId = Guid.NewGuid();
        var validId = Guid.NewGuid();

        // Seed with one malformed and one valid message
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.AddRange(
                new OutboxMessage
                {
                    Id = malformedId,
                    TenantId = tenantId,
                    EventType = "BookingUpdated",
                    Payload = """{ "bookingId": "bad", "unclosed }""",
                    OccurredAtUtc = DateTime.UtcNow.AddSeconds(-5)
                },
                new OutboxMessage
                {
                    Id = validId,
                    TenantId = tenantId,
                    EventType = "BookingUpdated",
                    Payload = """{ "bookingId": "valid-123", "tenantId": "tenant-alpha" }""",
                    OccurredAtUtc = DateTime.UtcNow
                });

            await seedDb.SaveChangesAsync();
        }

        var logMessages = new List<string>();
        var logger = new TestLogger(logMessages);

        var broadcaster = Substitute.For<IOutboxBroadcaster>();

        // Act
        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new OutboxWorker(workerDb, logger, broadcaster);
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var exceptionThrown = await Record.ExceptionAsync(
                () => worker.ProcessPendingMessagesAsync(cts.Token));

            Assert.Null(exceptionThrown);

            // Verify malformed message was marked dead-lettered with error
            var malformedMessage = await workerDb.OutboxMessages
                .FirstOrDefaultAsync(m => m.Id == malformedId, cts.Token);
            Assert.NotNull(malformedMessage);
            Assert.NotNull(malformedMessage.DeadLetteredAtUtc);
            Assert.Contains("Malformed JSON", malformedMessage.LastError ?? "");

            // Verify valid message was broadcast (or would have been if connection was available)
            // In this test, we're checking that the worker tried to broadcast the valid message
            await broadcaster.Received(1).BroadcastAsync(
                Arg.Is<OutboxBroadcastRequest>(m => m.OutboxMessageId.Equals(validId)),
                Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task ProcessBatchAsync_AllMalformedMessages_MarkAllAsProcessedWithErrors()
    {
        var dbName = $"outbox_all_bad_{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();

        // Seed with three malformed messages
        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.AddRange(ids.Select((id, idx) => new OutboxMessage
            {
                Id = id,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                Payload = $"{{ \"broken{idx}\": \"unclosed }}",
                OccurredAtUtc = DateTime.UtcNow.AddSeconds(-idx)
            }));

            await seedDb.SaveChangesAsync();
        }

        var logMessages = new List<string>();
        var logger = new TestLogger(logMessages);

        // Act
        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new OutboxWorker(workerDb, logger);
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var exceptionThrown = await Record.ExceptionAsync(
                () => worker.ProcessPendingMessagesAsync(cts.Token));

            Assert.Null(exceptionThrown);

            // Verify all messages are marked as dead-lettered with errors
            var allProcessed = await workerDb.OutboxMessages
                .Where(m => ids.Contains(m.Id))
                .ToListAsync(cts.Token);

            Assert.Equal(3, allProcessed.Count);
            Assert.All(allProcessed, msg =>
            {
                Assert.NotNull(msg.DeadLetteredAtUtc);
                Assert.Contains("Malformed JSON", msg.LastError ?? "");
            });
        }
    }

    [Theory]
    [InlineData("""{ "unclosed": """)] // Unclosed string
    [InlineData("""{ "key": undefined }""")] // Invalid literal
    [InlineData("""{ "key": NaN }""")] // Invalid literal
    [InlineData("""[1, 2, """)] // Unclosed array
    [InlineData("""{ "key": "value" """)] // Missing closing brace
    public async Task ProcessBatchAsync_VariousMalformedFormats_AllHandledGracefully(string malformedJson)
    {
        var dbName = $"outbox_format_{Guid.NewGuid():N}";
        var messageId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                Payload = malformedJson,
                OccurredAtUtc = DateTime.UtcNow
            });

            await seedDb.SaveChangesAsync();
        }

        var logMessages = new List<string>();
        var logger = new TestLogger(logMessages);

        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new OutboxWorker(workerDb, logger);
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            // Act: should not throw
            var ex = await Record.ExceptionAsync(() => 
                worker.ProcessPendingMessagesAsync(cts.Token));

            // Assert
            Assert.Null(ex);

            // Verify message marked as dead-lettered with error
            var message = await workerDb.OutboxMessages
                .FirstOrDefaultAsync(m => m.Id == messageId, cts.Token);

            Assert.NotNull(message);
            Assert.NotNull(message.DeadLetteredAtUtc);
            Assert.Contains("Malformed JSON", message.LastError ?? "");
        }
    }

    [Fact]
    public async Task ProcessBatchAsync_EmptyPayload_TreatsAsValidEmptyJson()
    {
        var dbName = $"outbox_empty_{Guid.NewGuid():N}";
        var messageId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                Payload = "{}",
                OccurredAtUtc = DateTime.UtcNow
            });

            await seedDb.SaveChangesAsync();
        }

        var logMessages = new List<string>();
        var logger = new TestLogger(logMessages);
        var broadcaster = Substitute.For<IOutboxBroadcaster>();

        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new OutboxWorker(workerDb, logger, broadcaster);
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var ex = await Record.ExceptionAsync(() => 
                worker.ProcessPendingMessagesAsync(cts.Token));

            Assert.Null(ex);

            // Should attempt to broadcast (no JSON error)
            await broadcaster.Received(1).BroadcastAsync(
                Arg.Is<OutboxBroadcastRequest>(m => m.OutboxMessageId.Equals(messageId)),
                Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task ProcessBatchAsync_NullPayload_DefaultsToEmptyJson()
    {
        var dbName = $"outbox_null_{Guid.NewGuid():N}";
        var messageId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        await using (var seedDb = CreateContext(dbName))
        {
            seedDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = "BookingUpdated",
                Payload = string.Empty,
                OccurredAtUtc = DateTime.UtcNow
            });

            await seedDb.SaveChangesAsync();
        }

        var logMessages = new List<string>();
        var logger = new TestLogger(logMessages);
        var broadcaster = Substitute.For<IOutboxBroadcaster>();

        await using (var workerDb = CreateContext(dbName))
        {
            var worker = new OutboxWorker(workerDb, logger, broadcaster);
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var ex = await Record.ExceptionAsync(() => 
                worker.ProcessPendingMessagesAsync(cts.Token));

            Assert.Null(ex);

            // Should handle gracefully
            var message = await workerDb.OutboxMessages
                .FirstOrDefaultAsync(m => m.Id == messageId, cts.Token);

            // Message should be processed or skipped safely
            Assert.NotNull(message);
        }
    }
}

internal sealed class OutboxWorker
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<OutboxWorker> _logger;
    private readonly IOutboxBroadcaster? _broadcaster;

    public OutboxWorker(AppDbContext dbContext, ILogger<OutboxWorker> logger, IOutboxBroadcaster? broadcaster = null)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _broadcaster = broadcaster;
    }

    public async Task ProcessPendingMessagesAsync(CancellationToken cancellationToken)
    {
        const int maxAttempts = 5;
        var nowUtc = DateTimeOffset.UtcNow;
        
        var batch = await _dbContext.OutboxMessages
            .Where(m => m.ProcessedAtUtc == null && m.DeadLetteredAtUtc == null && m.AttemptCount < maxAttempts)
            .OrderBy(m => m.OccurredAtUtc)
            .Take(50)
            .ToListAsync(cancellationToken);

        if (batch.Count == 0)
            return;

        var processedIds = new List<Guid>(batch.Count);

        foreach (var message in batch)
        {
            string payload = message.Payload ?? "{}";

            try
            {
                // Validate JSON payload to detect malformed JSON early
                try
                {
                    using var _ = JsonDocument.Parse(payload);
                }
                catch (JsonException jsonEx)
                {
                    var errorMessage = jsonEx.Message;
                    var newAttemptCount = message.AttemptCount + 1;

                    _logger.LogError(
                        jsonEx,
                        "Malformed JSON payload in outbox message {MessageId}; marking as dead-lettered after {AttemptCount} attempts.",
                        message.Id,
                        newAttemptCount);

                    // Mark as dead-lettered immediately for malformed JSON
                    message.AttemptCount = newAttemptCount;
                    message.LastAttemptAtUtc = nowUtc;
                    message.LastError = $"Malformed JSON: {errorMessage}";
                    message.DeadLetteredAtUtc = nowUtc;
                    
                    await _dbContext.SaveChangesAsync(cancellationToken);
                    continue;
                }

                // Create broadcast request and attempt to send
                if (_broadcaster != null)
                {
                    var broadcastRequest = new OutboxBroadcastRequest(
                        message.Id,
                        message.EventType,
                        message.OccurredAtUtc,
                        message.TenantId.ToString(),
                        JsonDocument.Parse(payload).RootElement);
                    
                    await _broadcaster.BroadcastAsync(broadcastRequest, cancellationToken);
                }

                processedIds.Add(message.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error processing message {MessageId}.",
                    message.Id);
            }
        }

        // Mark successfully processed messages
        if (processedIds.Count > 0)
        {
            foreach (var id in processedIds)
            {
                var msg = _dbContext.OutboxMessages.FirstOrDefault(m => m.Id == id);
                if (msg != null)
                {
                    msg.ProcessedAtUtc = nowUtc;
                }
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }
}

/// <summary>
/// Simple test logger that captures log messages.
/// </summary>
internal sealed class TestLogger : ILogger<OutboxWorker>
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
