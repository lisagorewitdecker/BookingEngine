using System.Net;
using System.Net.Sockets;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Testcontainers.PostgreSql;

namespace BookingEngine.IntegrationTests;

public sealed class MigrationStartupRetryTests
{
    [Fact]
    public async Task MigrateWithRetryAsync_SucceedsWhenPostgreSqlStartsAfterInitialFailure()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var hostPort = GetAvailableHostPort();
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("bookingdb")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .WithPortBinding(hostPort, 5432)
            .Build();

        var connectionString =
            $"Host=localhost;Port={hostPort};Database=bookingdb;Username=postgres;Password=postgres;Timeout=2";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options;
        await using var dbContext = new AppDbContext(options, Substitute.For<ITenantContext>());
        var logger = new TestLogger();

        var migrationTask = dbContext.MigrateWithRetryAsync(logger, cancellationSource.Token);
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationSource.Token);
        await postgres.StartAsync(cancellationSource.Token);
        await migrationTask.WaitAsync(cancellationSource.Token);

        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Information && entry.Message.Contains("migrations applied successfully"));
        Assert.Equal(0, await dbContext.OutboxMessages.CountAsync(cancellationSource.Token));
    }

    private static int GetAvailableHostPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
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
            Entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message);
}