extern alias worker;

using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace BookingEngine.IntegrationTests.Bookings;

[Collection(BookingEngineTestCollection.Name)]
public sealed class DatabaseRetryTests(BookingEngineWebAppFactory factory)
{
    [Theory]
    [InlineData(TransientCommitFaultPoint.BeforeCommit)]
    [InlineData(TransientCommitFaultPoint.AfterCommit)]
    public async Task CreateBooking_WhenCommitHasTransientFailure_CreatesExactlyOneBookingAndOutboxMessage(
        TransientCommitFaultPoint faultPoint)
    {
        var (tenantId, resourceId, startUtc, endUtc) = await SeedTenantAndResourceAsync();
        var idempotencyKey = Guid.NewGuid().ToString();
        factory.TransactionFaults.Arm(faultPoint);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());
        client.DefaultRequestHeaders.Add("Idempotency-Key", idempotencyKey);

        using var response = await client.PostAsJsonAsync("/api/bookings", new
        {
            ResourceId = resourceId,
            CustomerEmail = "retry@example.com",
            StartUtc = startUtc,
            EndUtc = endUtc
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, factory.TransactionFaults.FaultsTriggered);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await dbContext.Bookings.IgnoreQueryFilters()
            .CountAsync(booking => booking.TenantId == tenantId && booking.IdempotencyKey == idempotencyKey));
        Assert.Equal(1, await dbContext.OutboxMessages.IgnoreQueryFilters()
            .CountAsync(message => message.TenantId == tenantId &&
                                   message.EventType.EndsWith(nameof(BookingCreatedEvent))));
    }

    [Fact]
    public async Task CreateBooking_WhenSlotIsOccupied_StillReturnsSlotConflictWithRetriesEnabled()
    {
        var (tenantId, resourceId, startUtc, endUtc) = await SeedTenantAndResourceAsync();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());

        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var firstResponse = await client.PostAsJsonAsync("/api/bookings", new
        {
            ResourceId = resourceId,
            CustomerEmail = "first@example.com",
            StartUtc = startUtc,
            EndUtc = endUtc
        });
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);

        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var conflictResponse = await client.PostAsJsonAsync("/api/bookings", new
        {
            ResourceId = resourceId,
            CustomerEmail = "second@example.com",
            StartUtc = startUtc,
            EndUtc = endUtc
        });

        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
        using var problem = JsonDocument.Parse(await conflictResponse.Content.ReadAsStringAsync());
        Assert.Equal("booking.slot_conflict", problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task CreateBooking_WhenCommitVerificationMissesTheSavedBooking_StillReturnsCreated()
    {
        var (tenantId, resourceId, startUtc, endUtc) = await SeedTenantAndResourceAsync();
        var idempotencyKey = Guid.NewGuid().ToString();
        factory.TransactionFaults.Arm(TransientCommitFaultPoint.AfterCommit);
        factory.CommitVerificationFaults.Arm();

        try
        {
            using var client = CreateBookingClient(tenantId, idempotencyKey);
            using var response = await client.PostAsJsonAsync("/api/bookings", new
            {
                ResourceId = resourceId,
                CustomerEmail = "missed-verification@example.com",
                StartUtc = startUtc,
                EndUtc = endUtc
            });

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal(1, factory.TransactionFaults.FaultsTriggered);
            Assert.Equal(1, factory.CommitVerificationFaults.FaultsTriggered);

            var created = await response.Content.ReadFromJsonAsync<BookingDto>();
            Assert.NotNull(created);

            using var scope = factory.Services.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var savedBooking = Assert.Single(await dbContext.Bookings.IgnoreQueryFilters()
                .Where(booking => booking.TenantId == tenantId)
                .ToListAsync());
            Assert.Equal(savedBooking.Id, created.BookingId);
            Assert.Equal(1, await dbContext.OutboxMessages.IgnoreQueryFilters()
                .CountAsync(message => message.TenantId == tenantId &&
                                       message.EventType.EndsWith(nameof(BookingCreatedEvent))));
        }
        finally
        {
            factory.CommitVerificationFaults.Disarm();
        }
    }

    [Fact]
    public async Task CreateBooking_WhenSameIdempotencyKeyArrivesConcurrently_ReplaysTheSavedBooking()
    {
        const int requestCount = 4;
        var (tenantId, resourceId, startUtc, endUtc) = await SeedTenantAndResourceAsync();
        var payload = new
        {
            ResourceId = resourceId,
            CustomerEmail = "same-key@example.com",
            StartUtc = startUtc,
            EndUtc = endUtc
        };

        using var client = CreateBookingClient(tenantId, Guid.NewGuid().ToString());
        HttpResponseMessage[] responses;
        await using (var resourceLock = await HeldResourceLock.AcquireAsync(factory.ConnectionString, resourceId))
        {
            // Every request passes the first idempotency lookup, then waits for the lock held by this test.
            var requests = Enumerable.Range(0, requestCount)
                .Select(_ => client.PostAsJsonAsync("/api/bookings", payload))
                .ToArray();
            await resourceLock.WaitForWaitersAsync(requestCount);
            await resourceLock.ReleaseAsync();
            responses = await Task.WhenAll(requests);
        }

        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Created],
            responses.Select(response => response.StatusCode).Order().ToArray());

        var bookingIds = new HashSet<Guid>();
        foreach (var response in responses)
        {
            var booking = await response.Content.ReadFromJsonAsync<BookingDto>();
            Assert.NotNull(booking);
            Assert.NotEqual(Guid.Empty, booking.BookingId);
            bookingIds.Add(booking.BookingId);
            response.Dispose();
        }

        Assert.Single(bookingIds);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await dbContext.Bookings.IgnoreQueryFilters()
            .CountAsync(booking => booking.TenantId == tenantId));
        Assert.Equal(1, await dbContext.OutboxMessages.IgnoreQueryFilters()
            .CountAsync(message => message.TenantId == tenantId &&
                                   message.EventType.EndsWith(nameof(BookingCreatedEvent))));
    }

    [Fact]
    public async Task CreateBooking_WhenSameIdempotencyKeyArrivesConcurrentlyWithAnotherSlot_ReturnsPayloadMismatch()
    {
        var (tenantId, resourceId, startUtc, endUtc) = await SeedTenantAndResourceAsync();

        using var client = CreateBookingClient(tenantId, Guid.NewGuid().ToString());
        HttpResponseMessage[] responses;
        await using (var resourceLock = await HeldResourceLock.AcquireAsync(factory.ConnectionString, resourceId))
        {
            var requests = new[]
            {
                client.PostAsJsonAsync("/api/bookings", new
                {
                    ResourceId = resourceId,
                    CustomerEmail = "same-key@example.com",
                    StartUtc = startUtc,
                    EndUtc = endUtc
                }),
                client.PostAsJsonAsync("/api/bookings", new
                {
                    ResourceId = resourceId,
                    CustomerEmail = "same-key@example.com",
                    StartUtc = startUtc.AddHours(2),
                    EndUtc = endUtc.AddHours(2)
                })
            };
            await resourceLock.WaitForWaitersAsync(requests.Length);
            await resourceLock.ReleaseAsync();
            responses = await Task.WhenAll(requests);
        }

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        var rejected = Assert.Single(responses, response => response.StatusCode != HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("booking.idempotency_payload_mismatch", problem.RootElement.GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await dbContext.Bookings.IgnoreQueryFilters()
            .CountAsync(booking => booking.TenantId == tenantId));

        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task ReplaceAvailability_WhenCommitHasTransientFailure_LeavesOnlyRequestedSchedules()
    {
        using var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Add("X-Admin-Key", "integration-tests-admin-key-with-at-least-32-bytes");
        using var tenantResponse = await adminClient.PostAsJsonAsync(
            "/admin/tenants",
            new BookingEngine.Api.Features.Admin.Tenants.CreateTenantRequest(
                "Retry Availability Tenant",
                $"retry-avail-{Guid.NewGuid():N}"[..20],
                "UTC"));
        Assert.Equal(HttpStatusCode.Created, tenantResponse.StatusCode);
        var tenant = await tenantResponse.Content.ReadFromJsonAsync<BookingEngine.Api.Features.Admin.Tenants.CreateTenantResponse>();
        Assert.NotNull(tenant);

        using var resourceResponse = await adminClient.PostAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources",
            new BookingEngine.Api.Features.Admin.Resources.CreateResourceRequest(
                "Retry Availability Resource",
                ResourceType.Room));
        Assert.Equal(HttpStatusCode.Created, resourceResponse.StatusCode);
        var resource = await resourceResponse.Content.ReadFromJsonAsync<BookingEngine.Api.Features.Admin.Resources.CreateResourceResponse>();
        Assert.NotNull(resource);

        factory.TransactionFaults.Arm(TransientCommitFaultPoint.AfterCommit);
        using var response = await adminClient.PutAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources/{resource.ResourceId}/availability",
            new BookingEngine.Api.Features.Admin.Availability.ReplaceAvailabilityRequest(
            [
                new BookingEngine.Api.Features.Admin.Availability.AvailabilityWindowRequest(
                    DayOfWeek.Monday,
                    new TimeOnly(9, 0),
                    new TimeOnly(17, 0))
            ]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, factory.TransactionFaults.FaultsTriggered);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var schedules = await dbContext.AvailabilitySchedules.IgnoreQueryFilters()
            .Where(schedule => schedule.TenantId == tenant.TenantId && schedule.ResourceId == resource.ResourceId)
            .ToListAsync();
        var schedule = Assert.Single(schedules);
        Assert.Equal(DayOfWeek.Monday, schedule.DayOfWeek);
        Assert.Equal(new TimeOnly(9, 0), schedule.StartLocalTime);
        Assert.Equal(new TimeOnly(17, 0), schedule.EndLocalTime);
    }

    [Fact]
    public void ApiDbContextUsesRetryingExecutionStrategy()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        using var factoryContext = contextFactory.CreateDbContext();

        Assert.True(dbContext.Database.CreateExecutionStrategy().RetriesOnFailure);
        Assert.True(factoryContext.Database.CreateExecutionStrategy().RetriesOnFailure);
    }

    [Fact]
    public void WorkerDbContextUsesRetryingExecutionStrategy()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext, worker::BookingEngine.Worker.BackgroundOutboxTenantContext>();
        worker::BookingEngine.Worker.WorkerDatabaseServiceCollectionExtensions.AddWorkerDbContext(
            services,
            factory.ConnectionString);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        Assert.True(dbContext.Database.CreateExecutionStrategy().RetriesOnFailure);
    }

    [Fact]
    public async Task OutboxWorker_WhenFirstBatchQueryFailsTransiently_RetriesAndBroadcastsOnce()
    {
        var messageId = Guid.NewGuid();
        using (var seedScope = factory.Services.CreateScope())
        {
            var dbContext = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbContext.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = Guid.NewGuid(),
                EventType = "retry-test",
                Payload = "{}",
                OccurredAtUtc = DateTimeOffset.UtcNow
            });
            await dbContext.SaveChangesAsync();
        }

        var queryFault = new TransientQueryFaultInjector();
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext, worker::BookingEngine.Worker.BackgroundOutboxTenantContext>();
        services.AddSingleton<IInterceptor>(queryFault);
        worker::BookingEngine.Worker.WorkerDatabaseServiceCollectionExtensions.AddWorkerDbContext(
            services,
            factory.ConnectionString);

        using var provider = services.BuildServiceProvider();
        var broadcaster = new CountingBroadcaster(messageId);
        var worker = new worker::BookingEngine.Worker.OutboxProcessorWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new worker::BookingEngine.Worker.OutboxWorkerOptions()),
            NullLogger<worker::BookingEngine.Worker.OutboxProcessorWorker>.Instance,
            broadcaster);
        var processBatch = typeof(worker::BookingEngine.Worker.OutboxProcessorWorker)
            .GetMethod("ProcessBatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        try
        {
            var processedCount = await (Task<int>)processBatch.Invoke(worker, [CancellationToken.None])!;

            Assert.True(processedCount > 0);
            Assert.Equal(1, queryFault.FaultsTriggered);
            Assert.Equal(1, broadcaster.TargetCalls);

            using var verifyScope = factory.Services.CreateScope();
            var verifyDbContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var message = await verifyDbContext.OutboxMessages.IgnoreQueryFilters()
                .SingleAsync(candidate => candidate.Id == messageId);
            Assert.NotNull(message.ProcessedAtUtc);
        }
        finally
        {
            using var cleanupScope = factory.Services.CreateScope();
            var cleanupDbContext = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await cleanupDbContext.OutboxMessages.IgnoreQueryFilters()
                .Where(candidate => candidate.Id == messageId)
                .ExecuteDeleteAsync();
        }
    }

    private HttpClient CreateBookingClient(Guid tenantId, string idempotencyKey)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());
        client.DefaultRequestHeaders.Add("Idempotency-Key", idempotencyKey);
        return client;
    }

    private async Task<(Guid TenantId, Guid ResourceId, DateTime StartUtc, DateTime EndUtc)> SeedTenantAndResourceAsync()
    {
        var tenantId = Guid.NewGuid();
        var resourceId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var daysUntilMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0)
        {
            daysUntilMonday = 7;
        }

        var startUtc = DateTime.SpecifyKind(now.Date.AddDays(daysUntilMonday).AddHours(10), DateTimeKind.Utc);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = Tenant.Create("Retry Test Tenant", $"retry-{Guid.NewGuid():N}"[..14], "UTC", now);
        typeof(Tenant).GetProperty(nameof(Tenant.Id))!.SetValue(tenant, tenantId);
        dbContext.Tenants.Add(tenant);

        var resource = Resource.Create(tenantId, "Retry Test Resource", ResourceType.Room);
        typeof(Resource).GetProperty(nameof(Resource.Id))!.SetValue(resource, resourceId);
        dbContext.Resources.Add(resource);
        dbContext.AvailabilitySchedules.Add(AvailabilitySchedule.Create(
            tenantId,
            resourceId,
            DayOfWeek.Monday,
            new TimeOnly(9, 0),
            new TimeOnly(17, 0)));
        await dbContext.SaveChangesAsync();

        return (tenantId, resourceId, startUtc, startUtc.AddHours(1));
    }

    private sealed record BookingDto(Guid BookingId);

    // Holds the per-resource advisory lock that CreateBookingHandler takes, so requests queue up behind it.
    private sealed class HeldResourceLock : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly string _lockKey;
        private NpgsqlTransaction? _transaction;

        private HeldResourceLock(NpgsqlConnection connection, NpgsqlTransaction transaction, string lockKey)
        {
            _connection = connection;
            _transaction = transaction;
            _lockKey = lockKey;
        }

        public static async Task<HeldResourceLock> AcquireAsync(string connectionString, Guid resourceId)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync();
            var lockKey = resourceId.ToString();

            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))",
                connection,
                transaction);
            command.Parameters.AddWithValue("key", lockKey);
            await command.ExecuteNonQueryAsync();

            return new HeldResourceLock(connection, transaction, lockKey);
        }

        public async Task WaitForWaitersAsync(int expectedWaiters)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*) FROM pg_locks
                WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1
                  AND ((classid::bigint << 32) | objid::bigint) = hashtextextended(@key, 0)
                """,
                _connection,
                _transaction);
            command.Parameters.AddWithValue("key", _lockKey);

            var deadline = DateTime.UtcNow.AddSeconds(30);
            long waiters;
            do
            {
                waiters = (long)(await command.ExecuteScalarAsync())!;
                if (waiters == expectedWaiters)
                {
                    return;
                }

                await Task.Delay(50);
            }
            while (DateTime.UtcNow < deadline);

            throw new TimeoutException(
                $"Expected {expectedWaiters} requests to wait for the resource lock, but saw {waiters}.");
        }

        public async Task ReleaseAsync()
        {
            if (_transaction is null)
            {
                return;
            }

            await _transaction.CommitAsync();
            await _transaction.DisposeAsync();
            _transaction = null;
        }

        public async ValueTask DisposeAsync()
        {
            if (_transaction is not null)
            {
                await _transaction.DisposeAsync();
            }

            await _connection.DisposeAsync();
        }
    }

    private sealed class TransientQueryFaultInjector : DbCommandInterceptor
    {
        private int _armed = 1;

        public int FaultsTriggered { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                FaultsTriggered++;
                return ValueTask.FromException<InterceptionResult<DbDataReader>>(
                    new NpgsqlException("Injected transient query interruption.", new IOException("Injected socket interruption.")));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class CountingBroadcaster : worker::BookingEngine.Worker.Outbox.IOutboxBroadcaster
    {
        private readonly Guid _targetMessageId;

        public CountingBroadcaster(Guid targetMessageId)
        {
            _targetMessageId = targetMessageId;
        }

        public int TargetCalls { get; private set; }

        public Task BroadcastAsync(
            BookingEngine.Api.Contracts.OutboxBroadcastRequest request,
            CancellationToken cancellationToken)
        {
            if (request.OutboxMessageId == _targetMessageId)
            {
                TargetCalls++;
            }

            return Task.CompletedTask;
        }
    }
}