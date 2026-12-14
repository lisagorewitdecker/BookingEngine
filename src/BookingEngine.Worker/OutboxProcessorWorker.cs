using System.Text.Json;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Contracts;
using BookingEngine.Worker.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BookingEngine.Worker;

public sealed class OutboxWorkerOptions
{
    public const string SectionName = "OutboxWorker";

    /// <summary>
    /// Polling delay when no unprocessed outbox messages are found.
    /// </summary>
    public int PollIntervalMilliseconds { get; init; } = 1000;

    /// <summary>
    /// Maximum number of unprocessed outbox rows claimed per batch.
    /// </summary>
    public int BatchSize { get; init; } = 50;

    public string? HeartbeatFilePath { get; init; }
}

public sealed class OutboxProcessorWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxWorkerOptions _options;
    private readonly ILogger<OutboxProcessorWorker> _logger;
    private readonly IOutboxBroadcaster _broadcaster;
    private readonly OutboxWorkerHeartbeat? _heartbeat;

    public OutboxProcessorWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<OutboxWorkerOptions> options,
        ILogger<OutboxProcessorWorker> logger,
        IOutboxBroadcaster broadcaster,
        OutboxWorkerHeartbeat? heartbeat = null)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _broadcaster = broadcaster;
        _heartbeat = heartbeat;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OutboxProcessorWorker starting...");
        
        var pollDelay = TimeSpan.FromMilliseconds(Math.Max(100, _options.PollIntervalMilliseconds));

        while (!stoppingToken.IsCancellationRequested)
        {
            _heartbeat?.Beat();

            try
            {
                int processedCount = await ProcessBatchAsync(stoppingToken);

                if (processedCount == 0)
                {
                    await Task.Delay(pollDelay, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while polling and broadcasting outbox messages.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task<int> ProcessBatchAsync(CancellationToken stoppingToken)
    {
        const int maxAttempts = 5;

        using var scope = _scopeFactory.CreateScope();

        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var strategy = dbContext.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async ct =>
        {
            var nowUtc = DateTimeOffset.UtcNow;

            // Claim unprocessed, non-dead-lettered rows safely across multiple worker instances.
            // IgnoreQueryFilters() ensures tenant query filters do not interfere with outbox processing.
            var batch = await dbContext.OutboxMessages
                .FromSqlRaw(
                    """
                    SELECT "id", "tenant_id", "event_type", "payload", "occurred_at_utc", "attempt_count", "next_attempt_at_utc", "dead_lettered_at_utc"
                    FROM "outbox_messages"
                    WHERE "processed_at_utc" IS NULL
                    AND "dead_lettered_at_utc" IS NULL
                    AND "attempt_count" < {0}
                    AND ("next_attempt_at_utc" IS NULL OR "next_attempt_at_utc" <= {1})
                    ORDER BY "occurred_at_utc" ASC
                    LIMIT {2}
                    """,
                    maxAttempts,
                    nowUtc,
                    _options.BatchSize)
                .IgnoreQueryFilters()
                .Select((OutboxMessage m) => new OutboxRow(
                    m.Id,
                    m.TenantId,
                    m.EventType,
                    m.Payload,
                    m.OccurredAtUtc,
                    m.AttemptCount,
                    null,
                    m.NextAttemptAtUtc,
                    m.DeadLetteredAtUtc))
                .ToListAsync(ct);

            if (batch.Count == 0)
            {
                return 0;
            }

            var processedIds = new List<Guid>(batch.Count);

            foreach (var message in batch)
            {
                nowUtc = DateTimeOffset.UtcNow;
                string payload = message.Payload ?? "{}";

                try
                {
                    // Increment attempt count and record attempt time
                    var newAttemptCount = message.AttemptCount + 1;

                    // Validate JSON payload to detect malformed JSON early
                    try
                    {
                        using var _ = JsonDocument.Parse(payload);
                    }
                    catch (JsonException jsonEx)
                    {
                        var errorMessage = Truncate(jsonEx.Message, 2000);
                        
                        _logger.LogError(
                            jsonEx,
                            "Malformed JSON payload in outbox message {MessageId}; marking as dead-lettered after {AttemptCount} attempts.",
                            message.Id,
                            newAttemptCount);
                        
                        // Mark attempt and dead-letter immediately for malformed JSON
                        await dbContext.Database.ExecuteSqlRawAsync(
                            """
                            UPDATE "outbox_messages"
                            SET "attempt_count" = @p0, 
                                "last_attempt_at_utc" = @p1, 
                                "last_error" = @p2,
                                "dead_lettered_at_utc" = @p3,
                                "next_attempt_at_utc" = NULL
                            WHERE "id" = @p4
                            """,
                            [newAttemptCount, nowUtc, errorMessage, nowUtc, message.Id],
                            ct);
                        
                        continue;
                    }

                    // Create broadcast request and POST to API endpoint
                    var broadcastRequest = new OutboxBroadcastRequest(
                        message.Id,
                        message.EventType,
                        message.OccurredAtUtc,
                        message.TenantId.ToString(),
                        JsonDocument.Parse(payload).RootElement);

                    await _broadcaster.BroadcastAsync(broadcastRequest, ct);

                    processedIds.Add(message.Id);
                }
                catch (HttpRequestException ex) when (ex.StatusCode != null && (int)ex.StatusCode >= 500)
                {
                    // Server error - retry with backoff
                    var errorMessage = Truncate(ex.Message, 2000);
                    var newAttemptCount = message.AttemptCount + 1;

                    _logger.LogWarning(
                        ex,
                        "API returned server error while broadcasting message {MessageId} (attempt {AttemptCount}/{MaxAttempts}); will retry.",
                        message.Id,
                        newAttemptCount,
                        maxAttempts);

                    if (newAttemptCount >= maxAttempts)
                    {
                        await dbContext.Database.ExecuteSqlRawAsync(
                            """
                            UPDATE "outbox_messages"
                            SET "attempt_count" = @p0, 
                                "last_attempt_at_utc" = @p1, 
                                "last_error" = @p2,
                                "dead_lettered_at_utc" = @p3,
                                "next_attempt_at_utc" = NULL
                            WHERE "id" = @p4
                            """,
                            [newAttemptCount, nowUtc, errorMessage, nowUtc, message.Id],
                            ct);

                        _logger.LogError(
                            ex,
                            "Outbox message {OutboxId} ({EventType}) reached max attempts ({MaxAttempts}) and was dead-lettered.",
                            message.Id,
                            message.EventType,
                            maxAttempts);
                    }
                    else
                    {
                        var delay = OutboxBackoffPolicy.ComputeDelay(newAttemptCount);
                        var nextAttemptAtUtc = DateTimeOffset.UtcNow.Add(delay);

                        await dbContext.Database.ExecuteSqlRawAsync(
                            """
                            UPDATE "outbox_messages"
                            SET "attempt_count" = @p0, 
                                "last_attempt_at_utc" = @p1, 
                                "last_error" = @p2,
                                "next_attempt_at_utc" = @p3
                            WHERE "id" = @p4
                            """,
                            [newAttemptCount, nowUtc, errorMessage, nextAttemptAtUtc, message.Id],
                            ct);

                        _logger.LogWarning(
                            "Outbox message {MessageId} failed; backing off until {NextAttemptAtUtc:O}.",
                            message.Id,
                            nextAttemptAtUtc);
                    }
                }
                catch (HttpRequestException ex) when (ex.StatusCode == null)
                {
                    // Connection error or timeout - retry with backoff
                    var errorMessage = Truncate(ex.Message, 2000);
                    var newAttemptCount = message.AttemptCount + 1;

                    _logger.LogWarning(
                        ex,
                        "Connection error while broadcasting message {MessageId} (attempt {AttemptCount}/{MaxAttempts}); will retry.",
                        message.Id,
                        newAttemptCount,
                        maxAttempts);

                    if (newAttemptCount >= maxAttempts)
                    {
                        await dbContext.Database.ExecuteSqlRawAsync(
                            """
                            UPDATE "outbox_messages"
                            SET "attempt_count" = @p0, 
                                "last_attempt_at_utc" = @p1, 
                                "last_error" = @p2,
                                "dead_lettered_at_utc" = @p3,
                                "next_attempt_at_utc" = NULL
                            WHERE "id" = @p4
                            """,
                            [newAttemptCount, nowUtc, errorMessage, nowUtc, message.Id],
                            ct);

                        _logger.LogError(
                            ex,
                            "Outbox message {OutboxId} ({EventType}) reached max attempts ({MaxAttempts}) after connection errors and was dead-lettered.",
                            message.Id,
                            message.EventType,
                            maxAttempts);
                    }
                    else
                    {
                        var delay = OutboxBackoffPolicy.ComputeDelay(newAttemptCount);
                        var nextAttemptAtUtc = DateTimeOffset.UtcNow.Add(delay);

                        await dbContext.Database.ExecuteSqlRawAsync(
                            """
                            UPDATE "outbox_messages"
                            SET "attempt_count" = @p0, 
                                "last_attempt_at_utc" = @p1, 
                                "last_error" = @p2,
                                "next_attempt_at_utc" = @p3
                            WHERE "id" = @p4
                            """,
                            [newAttemptCount, nowUtc, errorMessage, nextAttemptAtUtc, message.Id],
                            ct);

                        _logger.LogWarning(
                            "Outbox message {MessageId} encountered connection error; backing off until {NextAttemptAtUtc:O}.",
                            message.Id,
                            nextAttemptAtUtc);
                    }
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    // Client error - dead-letter immediately
                    var errorMessage = Truncate(ex.Message, 2000);
                    var newAttemptCount = message.AttemptCount + 1;

                    _logger.LogError(
                        ex,
                        "API returned 400 BadRequest for message {MessageId}; dead-lettering immediately.",
                        message.Id);

                    await dbContext.Database.ExecuteSqlRawAsync(
                        """
                        UPDATE "outbox_messages"
                        SET "attempt_count" = @p0, 
                            "last_attempt_at_utc" = @p1, 
                            "last_error" = @p2,
                            "dead_lettered_at_utc" = @p3,
                            "next_attempt_at_utc" = NULL
                        WHERE "id" = @p4
                        """,
                        [newAttemptCount, nowUtc, errorMessage, nowUtc, message.Id],
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Unexpected error - treat as transient, retry with backoff
                    var errorMessage = Truncate(ex.Message, 2000);
                    var newAttemptCount = message.AttemptCount + 1;

                    _logger.LogWarning(
                        ex,
                        "Unexpected error while broadcasting message {MessageId} (attempt {AttemptCount}/{MaxAttempts}); will retry.",
                        message.Id,
                        newAttemptCount,
                        maxAttempts);

                    if (newAttemptCount >= maxAttempts)
                    {
                        await dbContext.Database.ExecuteSqlRawAsync(
                            """
                            UPDATE "outbox_messages"
                            SET "attempt_count" = @p0, 
                                "last_attempt_at_utc" = @p1, 
                                "last_error" = @p2,
                                "dead_lettered_at_utc" = @p3,
                                "next_attempt_at_utc" = NULL
                            WHERE "id" = @p4
                            """,
                            [newAttemptCount, nowUtc, errorMessage, nowUtc, message.Id],
                            ct);

                        _logger.LogError(
                            ex,
                            "Outbox message {OutboxId} ({EventType}) reached max attempts ({MaxAttempts}) and was dead-lettered.",
                            message.Id,
                            message.EventType,
                            maxAttempts);
                    }
                    else
                    {
                        var delay = OutboxBackoffPolicy.ComputeDelay(newAttemptCount);
                        var nextAttemptAtUtc = DateTimeOffset.UtcNow.Add(delay);

                        await dbContext.Database.ExecuteSqlRawAsync(
                            """
                            UPDATE "outbox_messages"
                            SET "attempt_count" = @p0, 
                                "last_attempt_at_utc" = @p1, 
                                "last_error" = @p2,
                                "next_attempt_at_utc" = @p3
                            WHERE "id" = @p4
                            """,
                            [newAttemptCount, nowUtc, errorMessage, nextAttemptAtUtc, message.Id],
                            ct);

                        _logger.LogWarning(
                            "Outbox message {MessageId} failed with unexpected error; backing off until {NextAttemptAtUtc:O}.",
                            message.Id,
                            nextAttemptAtUtc);
                    }
                }
                finally
                {
                    _heartbeat?.Beat();
                }
            }

            // Mark successfully processed messages
            if (processedIds.Count > 0)
            {
                _logger.LogInformation("Marking {ProcessedCount} messages as processed.", processedIds.Count);

                // Update processed messages using EF Core
                await dbContext.Database.ExecuteSqlRawAsync(
                    "UPDATE \"outbox_messages\" SET \"processed_at_utc\" = {0}, \"next_attempt_at_utc\" = NULL, \"last_error\" = NULL WHERE \"id\" = ANY({1})",
                    [DateTimeOffset.UtcNow, processedIds.ToArray()],
                    ct);
            }

            return processedIds.Count;
        }, stoppingToken);
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}

internal record OutboxRow(
    Guid Id,
    Guid TenantId,
    string EventType,
    string? Payload,
    DateTimeOffset OccurredAtUtc,
    int AttemptCount,
    DateTimeOffset? LastAttemptAtUtc,
    DateTimeOffset? NextAttemptAtUtc,
    DateTimeOffset? DeadLetteredAtUtc);
