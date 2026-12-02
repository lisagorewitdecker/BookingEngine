using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BookingEngine.Api.Common.Persistence;

public static class DatabaseMigrationExtensions
{
    private const int MaxDelayMilliseconds = 15_000;

    public static Task MigrateWithRetryAsync(
        this AppDbContext dbContext,
        ILogger logger,
        CancellationToken cancellationToken = default,
        int maxAttempts = 8)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(logger);

        return ExecuteWithRetryAsync(
            token => StartupMigrationLock.ExecuteAsync(
                dbContext,
                async migrationToken =>
                {
                    var pendingMigrations = (await dbContext.Database
                        .GetPendingMigrationsAsync(migrationToken))
                        .ToArray();
                    if (pendingMigrations.Length == 0)
                    {
                        logger.LogInformation(
                            "No pending EF Core migrations for {Database}; the database is already up to date.",
                            dbContext.Database.GetDbConnection().Database);
                        return;
                    }

                    logger.LogInformation(
                        "Found {PendingCount} pending EF Core migrations for {Database}.",
                        pendingMigrations.Length,
                        dbContext.Database.GetDbConnection().Database);
                    await dbContext.Database.MigrateAsync(migrationToken);
                },
                logger,
                token),
            logger,
            dbContext.Database.GetDbConnection().Database,
            maxAttempts,
            cancellationToken);
    }

    public static async Task ExecuteWithRetryAsync(
        Func<CancellationToken, Task> migrate,
        ILogger logger,
        string database,
        int maxAttempts,
        CancellationToken cancellationToken = default,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        ArgumentNullException.ThrowIfNull(migrate);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);

        delayAsync ??= Task.Delay;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogInformation(
                "Applying EF Core migrations to {Database} (attempt {Attempt}/{MaxAttempts})",
                database,
                attempt,
                maxAttempts);

            try
            {
                await migrate(cancellationToken);
                logger.LogInformation("EF Core migrations applied successfully to {Database}.", database);
                return;
            }
            catch (Exception exception)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(
                        "Database migration retry was cancelled during startup.",
                        exception,
                        cancellationToken);
                }

                if (attempt == maxAttempts || !IsTransientStartupFailure(exception))
                {
                    throw;
                }

                var baseDelayMilliseconds = (int)Math.Min(
                    MaxDelayMilliseconds,
                    500 * Math.Pow(2, attempt - 1));
                var delay = TimeSpan.FromMilliseconds(baseDelayMilliseconds + Random.Shared.Next(50, 250));

                logger.LogWarning(
                    exception,
                    "Transient PostgreSQL error during migration on attempt {Attempt}/{MaxAttempts}. Retrying in {DelayMs} ms.",
                    attempt,
                    maxAttempts,
                    delay.TotalMilliseconds);

                await delayAsync(delay, cancellationToken);
            }
        }
    }

    private static bool IsTransientStartupFailure(Exception exception)
    {
        var pendingExceptions = new Stack<Exception>();
        pendingExceptions.Push(exception);

        while (pendingExceptions.TryPop(out var current))
        {
            if (current is OperationCanceledException)
            {
                continue;
            }

            if (current is TimeoutException)
            {
                return true;
            }

            if (current is NpgsqlException npgsqlException &&
                (npgsqlException.IsTransient || npgsqlException.SqlState is "57P03" or "08001" or "08006"))
            {
                return true;
            }

            if (current is AggregateException aggregateException)
            {
                foreach (var innerException in aggregateException.InnerExceptions)
                {
                    pendingExceptions.Push(innerException);
                }
            }
            else if (current.InnerException is not null)
            {
                pendingExceptions.Push(current.InnerException);
            }
        }

        return false;
    }
}