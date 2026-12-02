using System.Collections.Concurrent;
using System.Net;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Testcontainers.PostgreSql;

namespace BookingEngine.IntegrationTests;

public sealed class StartupMigrationLockTests : IAsyncLifetime
{
    private const int StartupRounds = 3;

#pragma warning disable CS0618
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:17-alpine")
        .WithDatabase("bookingdb")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();
#pragma warning restore CS0618

    [Fact]
    public async Task ConcurrentProductionHosts_ApplyFreshDatabaseMigrationsOnce()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        for (var round = 0; round < StartupRounds; round++)
        {
            var databaseName = $"startup_lock_{Guid.NewGuid():N}";
            await CreateDatabaseAsync(databaseName, cancellationSource.Token);

            var firstLogs = new MigrationLogCapture();
            var secondLogs = new MigrationLogCapture();
            await using var firstFactory = CreateFactory(databaseName, firstLogs);
            await using var secondFactory = CreateFactory(databaseName, secondLogs);

            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstClientTask = StartClientAsync(firstFactory, startGate.Task);
            var secondClientTask = StartClientAsync(secondFactory, startGate.Task);
            startGate.SetResult();

            using var firstClient = await firstClientTask.WaitAsync(cancellationSource.Token);
            using var secondClient = await secondClientTask.WaitAsync(cancellationSource.Token);

            using var firstHealth = await firstClient.GetAsync("/health", cancellationSource.Token);
            using var secondHealth = await secondClient.GetAsync("/health", cancellationSource.Token);
            Assert.Equal(HttpStatusCode.OK, firstHealth.StatusCode);
            Assert.Equal(HttpStatusCode.OK, secondHealth.StatusCode);

            var databaseConnectionString = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
            {
                Database = databaseName
            }.ConnectionString;

            await using var connection = new NpgsqlConnection(databaseConnectionString);
            await connection.OpenAsync(cancellationSource.Token);
            Assert.Equal(8L, await ReadScalarAsync<long>(connection,
                "SELECT count(*) FROM \"__EFMigrationsHistory\"", cancellationSource.Token));
            Assert.Equal(1L, await ReadScalarAsync<long>(connection,
                "SELECT count(*) FROM pg_constraint WHERE conname = 'ex_bookings_no_overlap'", cancellationSource.Token));
            Assert.Equal(0L, await ReadScalarAsync<long>(connection,
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND granted", cancellationSource.Token));

            var logs = firstLogs.Messages.Concat(secondLogs.Messages).ToArray();
            Assert.Single(logs, message => message.Contains("Found", StringComparison.OrdinalIgnoreCase) &&
                                            message.Contains("pending EF Core migrations", StringComparison.OrdinalIgnoreCase));
            Assert.Single(logs, message => message.Contains("no pending EF Core migrations", StringComparison.OrdinalIgnoreCase));

            await DropDatabaseAsync(databaseName, cancellationSource.Token);
        }
    }

    [Fact]
    public async Task MigrateWithRetryAsync_WaitsUntilAnotherSessionReleasesStartupLock()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var databaseName = $"startup_lock_{Guid.NewGuid():N}";
        await CreateDatabaseAsync(databaseName, cancellationSource.Token);

        var connectionString = GetDatabaseConnectionString(databaseName);
        await using var lockHolder = new NpgsqlConnection(connectionString);
        await lockHolder.OpenAsync(cancellationSource.Token);
        await ExecuteLockCommandAsync(lockHolder, "pg_advisory_lock", cancellationSource.Token);

        await using var dbContext = CreateDbContext(connectionString);
        var migrationTask = dbContext.MigrateWithRetryAsync(
            new TestLogger(),
            cancellationSource.Token);

        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationSource.Token);
        Assert.False(migrationTask.IsCompleted);

        await ExecuteLockCommandAsync(lockHolder, "pg_advisory_unlock", cancellationSource.Token);
        await migrationTask.WaitAsync(cancellationSource.Token);

        Assert.Empty(await dbContext.Database.GetPendingMigrationsAsync(cancellationSource.Token));
        Assert.False(dbContext.Database.HasPendingModelChanges());
        await DropDatabaseAsync(databaseName, cancellationSource.Token);
    }

    [Fact]
    public async Task StartupMigrationLock_ReleasesLockWhenActionThrows()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var databaseName = $"startup_lock_{Guid.NewGuid():N}";
        await CreateDatabaseAsync(databaseName, cancellationSource.Token);

        await using var dbContext = CreateDbContext(GetDatabaseConnectionString(databaseName));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => StartupMigrationLock.ExecuteAsync(
            dbContext,
            _ => Task.FromException(new InvalidOperationException("expected test failure")),
            new TestLogger(),
            cancellationSource.Token));

        Assert.Equal("expected test failure", exception.Message);

        await using var verificationConnection = new NpgsqlConnection(GetDatabaseConnectionString(databaseName));
        await verificationConnection.OpenAsync(cancellationSource.Token);
        Assert.True(await ExecuteTryLockCommandAsync(verificationConnection, cancellationSource.Token));
        await ExecuteLockCommandAsync(verificationConnection, "pg_advisory_unlock", cancellationSource.Token);
        await DropDatabaseAsync(databaseName, cancellationSource.Token);
    }

    public async Task InitializeAsync() => await _postgres.StartAsync();

    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    private WebApplicationFactory<Program> CreateFactory(string databaseName, MigrationLogCapture logs)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            Database = databaseName
        }.ConnectionString;

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "true");
            builder.UseSetting("ConnectionStrings:bookingdb", connectionString);
            builder.UseSetting("Jwt:SigningKey", "startup-migration-tests-signing-key-with-32-bytes");
            builder.UseSetting("Jwt:Issuer", "startup-migration-tests");
            builder.UseSetting("Jwt:Audience", "startup-migration-tests-client");
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });
    }

    private static async Task<HttpClient> StartClientAsync(
        WebApplicationFactory<Program> factory,
        Task startGate)
    {
        await startGate;
        return factory.CreateClient();
    }

    private async Task CreateDatabaseAsync(string databaseName, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(GetMaintenanceConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task DropDatabaseAsync(string databaseName, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(GetMaintenanceConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private string GetDatabaseConnectionString(string databaseName) =>
        new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            Database = databaseName
        }.ConnectionString;

    private string GetMaintenanceConnectionString() =>
        new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            Database = "postgres"
        }.ConnectionString;

    private static AppDbContext CreateDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AppDbContext(options, Substitute.For<ITenantContext>());
    }

    private static async Task ExecuteLockCommandAsync(
        NpgsqlConnection connection,
        string functionName,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {functionName}(hashtextextended(@lock_name, 0))",
            connection);
        command.Parameters.AddWithValue("lock_name", StartupMigrationLock.LockName);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<bool> ExecuteTryLockCommandAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(hashtextextended(@lock_name, 0))",
            connection);
        command.Parameters.AddWithValue("lock_name", StartupMigrationLock.LockName);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<T> ReadScalarAsync<T>(
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private sealed class MigrationLogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Information)
                {
                    messages.Enqueue(formatter(state, exception));
                }
            }
        }
    }

    private sealed class TestLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }
}