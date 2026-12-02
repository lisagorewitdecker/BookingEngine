using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Testcontainers.PostgreSql;

namespace BookingEngine.IntegrationTests;

public sealed class TransientMigrationRetryTests : IClassFixture<TransientMigrationRetryPostgresFixture>
{
    private const int DefaultMaximumAttempts = 5;

    private readonly TransientMigrationRetryPostgresFixture _fixture;

    public TransientMigrationRetryTests(TransientMigrationRetryPostgresFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(ProxyFaultMode.CloseConnection)]
    [InlineData(ProxyFaultMode.DatabaseStartingUp)]
    public async Task MigrateWithRetryAsync_RetriesTransientConnections_AndCreatesSchema(ProxyFaultMode faultMode)
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var databaseName = CreateDatabaseName();
        await using var proxy = new FaultInjectingTcpProxy(
            _fixture.Postgres.Hostname,
            _fixture.Postgres.GetMappedPublicPort(5432),
            failFirstConnections: 2,
            faultMode);
        var logger = new TestLogger();

        await using var dbContext = CreateDbContext(
            CreateConnectionString(proxy.Port, databaseName),
            Substitute.For<ITenantContext>());

        await dbContext.MigrateWithRetryAsync(
            logger,
            cancellationSource.Token,
            maxAttempts: DefaultMaximumAttempts);

        Assert.Equal(2, proxy.FaultedConnections);
        Assert.True(proxy.ForwardedConnections >= 1);

        var migrationAttempts = logger.Entries
            .Where(entry => entry.Level == LogLevel.Information &&
                            entry.Message.Contains("Applying EF Core migrations", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(new[] { 1, 2, 3 }, migrationAttempts
            .Select(entry => entry.Properties["Attempt"])
            .Cast<int>());

        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToArray();
        Assert.Equal(2, warnings.Length);
        for (var index = 0; index < warnings.Length; index++)
        {
            Assert.NotNull(warnings[index].Exception);
            Assert.Equal(index + 1, warnings[index].Properties["Attempt"]);
            Assert.Equal(DefaultMaximumAttempts, warnings[index].Properties["MaxAttempts"]);
        }

        Assert.Single(logger.Entries, entry =>
            entry.Level == LogLevel.Information &&
            entry.Message.Contains("migrations applied successfully", StringComparison.Ordinal));

        Assert.Empty(await dbContext.Database.GetPendingMigrationsAsync(cancellationSource.Token));
        Assert.NotEmpty(await dbContext.Database.GetAppliedMigrationsAsync(cancellationSource.Token));

        var tables = await ReadPublicTablesAsync(databaseName, cancellationSource.Token);
        Assert.Contains("outbox_messages", tables);
        Assert.Contains("bookings", tables);
        Assert.Contains("resources", tables);
        Assert.Contains("__EFMigrationsHistory", tables);
    }

    [Fact]
    public async Task MigrateWithRetryAsync_ThrowsAfterMaximumTransientAttempts()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var databaseName = CreateDatabaseName();
        await using var proxy = new FaultInjectingTcpProxy(
            _fixture.Postgres.Hostname,
            _fixture.Postgres.GetMappedPublicPort(5432),
            failFirstConnections: 3,
            ProxyFaultMode.DatabaseStartingUp);
        var logger = new TestLogger();

        await using var dbContext = CreateDbContext(
            CreateConnectionString(proxy.Port, databaseName),
            Substitute.For<ITenantContext>());

        var exception = await Record.ExceptionAsync(() => dbContext.MigrateWithRetryAsync(
            logger,
            cancellationSource.Token,
            maxAttempts: 3));

        Assert.NotNull(exception);
        Assert.Equal(3, proxy.FaultedConnections);
        Assert.Equal(0, proxy.ForwardedConnections);
        Assert.Equal(3, logger.Entries.Count(entry =>
            entry.Level == LogLevel.Information &&
            entry.Message.Contains("Applying EF Core migrations", StringComparison.Ordinal)));
        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Warning));
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Information &&
            entry.Message.Contains("migrations applied successfully", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MigrateWithRetryAsync_DoesNotRetryInvalidCredentials()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var databaseName = CreateDatabaseName();
        await using var proxy = new FaultInjectingTcpProxy(
            _fixture.Postgres.Hostname,
            _fixture.Postgres.GetMappedPublicPort(5432),
            failFirstConnections: 0,
            ProxyFaultMode.DatabaseStartingUp);
        var logger = new TestLogger();

        await using var dbContext = CreateDbContext(
            CreateConnectionString(proxy.Port, databaseName, password: "invalid-password"),
            Substitute.For<ITenantContext>());

        var exception = await Record.ExceptionAsync(() => dbContext.MigrateWithRetryAsync(
            logger,
            cancellationSource.Token,
            maxAttempts: DefaultMaximumAttempts));

        Assert.NotNull(exception);
        Assert.Contains(FindExceptions(exception), current =>
            current is PostgresException { SqlState: "28P01" });
        Assert.Equal(1, logger.Entries.Count(entry =>
            entry.Level == LogLevel.Information &&
            entry.Message.Contains("Applying EF Core migrations", StringComparison.Ordinal)));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Information &&
            entry.Message.Contains("migrations applied successfully", StringComparison.Ordinal));
        Assert.True(proxy.ForwardedConnections >= 1);
    }

    private static AppDbContext CreateDbContext(string connectionString, ITenantContext tenantContext)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options;

        return new AppDbContext(options, tenantContext);
    }

    private static string CreateConnectionString(int port, string databaseName, string password = "postgres") =>
        $"Host=127.0.0.1;Port={port};Database={databaseName};Username=postgres;Password={password};" +
        "SSL Mode=Disable;GSS Encryption Mode=Disable;Timeout=3;Command Timeout=10";

    private static string CreateDatabaseName() => $"migration_retry_{Guid.NewGuid():N}";

    private async Task<HashSet<string>> ReadPublicTablesAsync(string databaseName, CancellationToken cancellationToken)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.Postgres.GetConnectionString())
        {
            Database = databaseName
        }.ConnectionString;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT table_name
            FROM information_schema.tables
            WHERE table_schema = 'public'
              AND table_name IN ('outbox_messages', 'bookings', 'resources', '__EFMigrationsHistory')
            """;

        var tables = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static IEnumerable<Exception> FindExceptions(Exception exception)
    {
        var pending = new Stack<Exception>();
        pending.Push(exception);

        while (pending.TryPop(out var current))
        {
            yield return current;

            if (current is AggregateException aggregateException)
            {
                foreach (var innerException in aggregateException.InnerExceptions)
                {
                    pending.Push(innerException);
                }
            }
            else if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }
    }

    public enum ProxyFaultMode
    {
        CloseConnection,
        DatabaseStartingUp
    }

    private sealed class FaultInjectingTcpProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopSource = new();
        private readonly ConcurrentBag<Task> _connections = [];
        private readonly string _upstreamHost;
        private readonly int _upstreamPort;
        private readonly int _failFirstConnections;
        private readonly ProxyFaultMode _faultMode;
        private readonly Task _acceptTask;
        private int _acceptedConnections;
        private int _faultedConnections;
        private int _forwardedConnections;

        public FaultInjectingTcpProxy(
            string upstreamHost,
            int upstreamPort,
            int failFirstConnections,
            ProxyFaultMode faultMode)
        {
            _upstreamHost = upstreamHost;
            _upstreamPort = upstreamPort;
            _failFirstConnections = failFirstConnections;
            _faultMode = faultMode;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = AcceptConnectionsAsync(_stopSource.Token);
        }

        public int Port { get; }

        public int FaultedConnections => Volatile.Read(ref _faultedConnections);

        public int ForwardedConnections => Volatile.Read(ref _forwardedConnections);

        public async ValueTask DisposeAsync()
        {
            await _stopSource.CancelAsync();
            _listener.Stop();

            try
            {
                await _acceptTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException) when (_stopSource.IsCancellationRequested)
            {
            }

            try
            {
                await Task.WhenAll(_connections.ToArray());
            }
            catch (OperationCanceledException)
            {
            }

            _stopSource.Dispose();
        }

        private async Task AcceptConnectionsAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                _connections.Add(HandleConnectionAsync(client, cancellationToken));
            }
        }

        private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            {
                try
                {
                    var connectionNumber = Interlocked.Increment(ref _acceptedConnections);
                    if (connectionNumber <= _failFirstConnections)
                    {
                        var stream = client.GetStream();
                        if (_faultMode == ProxyFaultMode.CloseConnection)
                        {
                            await ReadStartupMessageAsync(stream, cancellationToken);
                        }
                        else
                        {
                            await SendStartupFailureAsync(stream, cancellationToken);
                        }

                        Interlocked.Increment(ref _faultedConnections);
                        return;
                    }

                    using var upstream = new TcpClient();
                    await upstream.ConnectAsync(_upstreamHost, _upstreamPort, cancellationToken);
                    Interlocked.Increment(ref _forwardedConnections);

                    var clientToServer = client.GetStream().CopyToAsync(upstream.GetStream(), cancellationToken);
                    var serverToClient = upstream.GetStream().CopyToAsync(client.GetStream(), cancellationToken);
                    await Task.WhenAll(clientToServer, serverToClient);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                }
            }
        }

        private async Task SendStartupFailureAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            while (true)
            {
                var packet = await ReadPacketAsync(stream, cancellationToken);
                if (packet is null)
                {
                    return;
                }

                var requestCode = packet.Length == 8
                    ? BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(4, 4))
                    : 0;
                if (requestCode is 80877103 or 80877104)
                {
                    await stream.WriteAsync(new byte[] { (byte)'N' }, cancellationToken);
                    continue;
                }

                await stream.WriteAsync(CreateStartupErrorResponse(), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                return;
            }
        }

        private static async Task ReadStartupMessageAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            while (true)
            {
                var packet = await ReadPacketAsync(stream, cancellationToken);
                if (packet is null)
                {
                    return;
                }

                var requestCode = packet.Length == 8
                    ? BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(4, 4))
                    : 0;
                if (requestCode is not (80877103 or 80877104))
                {
                    return;
                }

                await stream.WriteAsync(new byte[] { (byte)'N' }, cancellationToken);
            }
        }

        private static async Task<byte[]?> ReadPacketAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var header = new byte[sizeof(int)];
            if (!await ReadExactlyAsync(stream, header, cancellationToken))
            {
                return null;
            }

            var packetLength = BinaryPrimitives.ReadInt32BigEndian(header);
            if (packetLength < sizeof(int) || packetLength > 16_384)
            {
                throw new IOException($"Invalid PostgreSQL startup packet length: {packetLength}.");
            }

            var packet = new byte[sizeof(int) + packetLength - sizeof(int)];
            header.CopyTo(packet, 0);
            if (!await ReadExactlyAsync(stream, packet.AsMemory(sizeof(int)), cancellationToken))
            {
                return null;
            }

            return packet;
        }

        private static async Task<bool> ReadExactlyAsync(
            NetworkStream stream,
            Memory<byte> buffer,
            CancellationToken cancellationToken)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var bytesRead = await stream.ReadAsync(buffer[offset..], cancellationToken);
                if (bytesRead == 0)
                {
                    return false;
                }

                offset += bytesRead;
            }

            return true;
        }

        private static byte[] CreateStartupErrorResponse()
        {
            var fields = Encoding.UTF8.GetBytes(
                "SFATAL\0VFATAL\0C57P03\0Mdatabase system is starting up\0\0");
            var response = new byte[1 + sizeof(int) + fields.Length];
            response[0] = (byte)'E';
            BinaryPrimitives.WriteInt32BigEndian(response.AsSpan(1, sizeof(int)), sizeof(int) + fields.Length);
            fields.CopyTo(response, 1 + sizeof(int));
            return response;
        }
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

public sealed class TransientMigrationRetryPostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("postgres")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public async Task InitializeAsync()
    {
        await Postgres.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await Postgres.DisposeAsync();
    }
}