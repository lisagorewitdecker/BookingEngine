using System.Net.Sockets;
using BookingEngine.Api.Common.Persistence;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BookingEngine.UnitTests;

public sealed class DatabaseMigrationRetryTests
{
    [Fact]
    public async Task ExecuteWithRetryAsync_SucceedsOnFirstAttempt_LogsStartAndSuccess()
    {
        var logger = new TestLogger();
        var calls = 0;

        await DatabaseMigrationExtensions.ExecuteWithRetryAsync(
            _ =>
            {
                calls++;
                return Task.CompletedTask;
            },
            logger,
            "bookingdb",
            maxAttempts: 8,
            delayAsync: (_, _) => Task.CompletedTask);

        Assert.Equal(1, calls);
        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Information));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_RetriesTransientErrorsWithBackoffAndStructuredLogs()
    {
        var logger = new TestLogger();
        var delays = new List<TimeSpan>();
        var calls = 0;
        var transientFailure = new NpgsqlException(
            "Connection refused.",
            new SocketException((int)SocketError.ConnectionRefused));

        await DatabaseMigrationExtensions.ExecuteWithRetryAsync(
            _ =>
            {
                calls++;
                if (calls < 4)
                {
                    throw transientFailure;
                }

                return Task.CompletedTask;
            },
            logger,
            "bookingdb",
            maxAttempts: 8,
            delayAsync: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        Assert.Equal(4, calls);
        Assert.Equal(3, delays.Count);
        AssertDelayInRange(delays[0], 500);
        AssertDelayInRange(delays[1], 1_000);
        AssertDelayInRange(delays[2], 2_000);

        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToArray();
        Assert.Equal(3, warnings.Length);
        for (var index = 0; index < warnings.Length; index++)
        {
            Assert.Same(transientFailure, warnings[index].Exception);
            Assert.Equal(index + 1, warnings[index].Properties["Attempt"]);
            Assert.Equal(8, warnings[index].Properties["MaxAttempts"]);
            Assert.Equal(delays[index].TotalMilliseconds, warnings[index].Properties["DelayMs"]);
        }
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_CapsBackoffAndRethrowsFinalTransientFailure()
    {
        var logger = new TestLogger();
        var delays = new List<TimeSpan>();
        var calls = 0;
        var transientFailure = new TimeoutException("PostgreSQL is not ready.");

        var thrown = await Assert.ThrowsAsync<TimeoutException>(() =>
            DatabaseMigrationExtensions.ExecuteWithRetryAsync(
                _ =>
                {
                    calls++;
                    throw transientFailure;
                },
                logger,
                "bookingdb",
                maxAttempts: 10,
                delayAsync: (delay, _) =>
                {
                    delays.Add(delay);
                    return Task.CompletedTask;
                }));

        Assert.Same(transientFailure, thrown);
        Assert.Equal(10, calls);
        Assert.Equal(9, delays.Count);

        var expectedBaseDelays = new[] { 500, 1_000, 2_000, 4_000, 8_000, 15_000, 15_000, 15_000, 15_000 };
        for (var index = 0; index < expectedBaseDelays.Length; index++)
        {
            AssertDelayInRange(delays[index], expectedBaseDelays[index]);
        }
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_FailsFastForNonTransientErrors()
    {
        Exception[] failures =
        [
            new PostgresException("Invalid SQL.", "ERROR", "ERROR", "42601"),
            new PostgresException("Invalid password.", "FATAL", "FATAL", "28P01"),
            new InvalidOperationException("Invalid database configuration."),
            new OperationCanceledException("Migration was cancelled.", new TimeoutException("Timed out."))
        ];

        foreach (var failure in failures)
        {
            var calls = 0;
            var thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
                DatabaseMigrationExtensions.ExecuteWithRetryAsync(
                    _ =>
                    {
                        calls++;
                        throw failure;
                    },
                    new TestLogger(),
                    "bookingdb",
                    maxAttempts: 8,
                    delayAsync: (_, _) => Task.CompletedTask));

            Assert.Same(failure, thrown);
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_RetriesWrappedStartupExceptionsAndAggregateFailures()
    {
        Exception[] failures =
        [
            new TimeoutException("Connection timed out."),
            new NpgsqlException("Connection dropped.", new IOException("Socket closed.")),
            new PostgresException("Database is starting up.", "FATAL", "FATAL", "57P03"),
            new InvalidOperationException(
                "EF Core detected a likely transient failure.",
                new PostgresException("Database is starting up.", "FATAL", "FATAL", "57P03")),
            new AggregateException(new IOException("Connection dropped."), new TimeoutException("Timed out."))
        ];

        foreach (var failure in failures)
        {
            var calls = 0;

            await DatabaseMigrationExtensions.ExecuteWithRetryAsync(
                _ =>
                {
                    calls++;
                    if (calls == 1)
                    {
                        throw failure;
                    }

                    return Task.CompletedTask;
                },
                new TestLogger(),
                "bookingdb",
                maxAttempts: 2,
                delayAsync: (_, _) => Task.CompletedTask);

            Assert.Equal(2, calls);
        }
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_CancellationDuringBackoffStopsFurtherAttempts()
    {
        using var cancellationSource = new CancellationTokenSource();
        var calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DatabaseMigrationExtensions.ExecuteWithRetryAsync(
                _ =>
                {
                    calls++;
                    throw new TimeoutException("PostgreSQL is not ready.");
                },
                new TestLogger(),
                "bookingdb",
                maxAttempts: 8,
                cancellationToken: cancellationSource.Token,
                delayAsync: (_, _) =>
                {
                    cancellationSource.Cancel();
                    return Task.FromCanceled(cancellationSource.Token);
                }));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_RejectsNonPositiveAttemptLimit()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            DatabaseMigrationExtensions.ExecuteWithRetryAsync(
                _ => Task.CompletedTask,
                new TestLogger(),
                "bookingdb",
                maxAttempts: 0));
    }

    private static void AssertDelayInRange(TimeSpan delay, int expectedBaseMilliseconds)
    {
        Assert.InRange(delay.TotalMilliseconds, expectedBaseMilliseconds + 50, expectedBaseMilliseconds + 249);
    }

    private sealed class TestLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> structuredState
                ? structuredState.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();

            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception, properties));
        }
    }

    private sealed record LogEntry(
        LogLevel Level,
        string Message,
        Exception? Exception,
        IReadOnlyDictionary<string, object?> Properties);
}