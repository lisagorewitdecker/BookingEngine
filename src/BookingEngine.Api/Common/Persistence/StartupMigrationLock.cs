using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BookingEngine.Api.Common.Persistence;

public static class StartupMigrationLock
{
    public const string LockName = "BookingEngine.Api.StartupMigrations";

    public static async Task ExecuteAsync(
        AppDbContext dbContext,
        Func<CancellationToken, Task> action,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(logger);

        await EnsureDatabaseExistsAsync(dbContext, cancellationToken);

        var connectionString = dbContext.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The database connection string is unavailable.");
        var connectionStringBuilder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            KeepAlive = 30
        };

        await using var connection = new NpgsqlConnection(connectionStringBuilder.ConnectionString);
        var lockAcquired = false;

        try
        {
            await connection.OpenAsync(cancellationToken);

            await using var tryLockCommand = new NpgsqlCommand(
                "SELECT pg_try_advisory_lock(hashtextextended(@lock_name, 0))",
                connection);
            tryLockCommand.Parameters.AddWithValue("lock_name", LockName);

            lockAcquired = (bool)(await tryLockCommand.ExecuteScalarAsync(cancellationToken))!;
            if (!lockAcquired)
            {
                var database = dbContext.Database.GetDbConnection().Database;
                logger.LogInformation(
                    "Another API instance holds the startup migration lock for {Database}; waiting.",
                    database);

                await using var lockCommand = new NpgsqlCommand(
                    "SELECT pg_advisory_lock(hashtextextended(@lock_name, 0))",
                    connection);
                lockCommand.CommandTimeout = 0;
                lockCommand.Parameters.AddWithValue("lock_name", LockName);
                await lockCommand.ExecuteNonQueryAsync(cancellationToken);
                lockAcquired = true;
            }

            await action(cancellationToken);
        }
        finally
        {
            if (lockAcquired)
            {
                try
                {
                    await using var unlockCommand = new NpgsqlCommand(
                        "SELECT pg_advisory_unlock(hashtextextended(@lock_name, 0))",
                        connection);
                    unlockCommand.Parameters.AddWithValue("lock_name", LockName);
                    var unlocked = (bool)(await unlockCommand.ExecuteScalarAsync(CancellationToken.None))!;
                    if (!unlocked)
                    {
                        logger.LogWarning("The startup migration lock for {Database} was not held during release.",
                            dbContext.Database.GetDbConnection().Database);
                    }
                }
                catch (Exception exception)
                {
                    logger.LogWarning(
                        exception,
                        "Could not explicitly release the startup migration lock for {Database}; closing its dedicated connection.",
                        dbContext.Database.GetDbConnection().Database);
                }
            }

            try
            {
                await connection.CloseAsync();
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Could not close the dedicated startup migration connection for {Database} cleanly.",
                    dbContext.Database.GetDbConnection().Database);
            }
        }
    }

    private static async Task EnsureDatabaseExistsAsync(AppDbContext dbContext, CancellationToken cancellationToken)
    {
        var databaseCreator = dbContext.Database.GetService<IRelationalDatabaseCreator>();
        if (await databaseCreator.ExistsAsync(cancellationToken))
        {
            return;
        }

        try
        {
            await databaseCreator.CreateAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DuplicateDatabase)
        {
            // A concurrent API instance created the database after ExistsAsync returned false.
        }
    }
}