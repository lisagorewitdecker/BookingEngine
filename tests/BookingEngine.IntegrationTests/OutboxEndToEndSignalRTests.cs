extern alias worker;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Hubs;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.Redis;

using ApiOutboxBroadcaster = worker::BookingEngine.Worker.Outbox.ApiOutboxBroadcaster;
using InternalBroadcastOptions = worker::BookingEngine.Worker.Outbox.InternalBroadcastOptions;
using OutboxProcessorWorker = worker::BookingEngine.Worker.OutboxProcessorWorker;
using OutboxWorkerOptions = worker::BookingEngine.Worker.OutboxWorkerOptions;

namespace BookingEngine.IntegrationTests;

[Collection("Outbox worker recovery")]
public sealed class OutboxEndToEndSignalRTests(BookingEngineWebAppFactory factory)
{
    private const string TestApiKey = "integration-test-internal-broadcast-key";
    private const string JwtIssuer = "booking-engine-integration-tests";
    private const string JwtAudience = "booking-engine-integration-test-client";
    private const string JwtSigningSecret = "integration-tests-only-signing-key-with-32-bytes";
    private static readonly JsonSerializerOptions EventJsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task BookingCreate_EmitsBookingCreatedEvent_OnlyToSubscribedTenantOnBookingsHub()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tenantAId = Guid.NewGuid();
        var tenantBId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var startUtc = now.AddDays(1);
        var endUtc = startUtc.AddHours(1);
        const string customerEmail = "customer@example.com";

        var tenantAReceivedMessages = Channel.CreateUnbounded<JsonElement>();
        var tenantBReceivedMessages = Channel.CreateUnbounded<JsonElement>();
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningSecret));
        await using var apiFactory = CreateApiFactory(factory, signingKey);
        await using var tenantAConnection = await ConnectTenantClientAsync(
            apiFactory,
            tenantAId,
            signingKey,
            message => tenantAReceivedMessages.Writer.TryWrite(message),
            cts.Token);
        await using var tenantBConnection = await ConnectTenantClientAsync(
            apiFactory,
            tenantBId,
            signingKey,
            message => tenantBReceivedMessages.Writer.TryWrite(message),
            cts.Token);

        var resource = Resource.Create(tenantAId, "Conference Room A", ResourceType.Room);
        var booking = Booking.Create(
            tenantAId,
            resource,
            customerEmail,
            idempotencyKey: $"e2e-{Guid.NewGuid():N}",
            startUtc,
            endUtc,
            now,
            autoConfirm: false);
        var createdEvent = Assert.IsType<BookingCreatedEvent>(Assert.Single(booking.DomainEvents));

        try
        {
            await using (var domainScope = apiFactory.Services.CreateAsyncScope())
            {
                var db = domainScope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Resources.Add(resource);
                db.Bookings.Add(booking);
                await db.SaveChangesAsync(cts.Token);
            }

            await using (var verifyOutboxScope = apiFactory.Services.CreateAsyncScope())
            {
                var db = verifyOutboxScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var pendingMessage = await db.OutboxMessages
                    .IgnoreQueryFilters()
                    .SingleAsync(message => message.Id == createdEvent.EventId, cts.Token);

                Assert.Equal(tenantAId, pendingMessage.TenantId);
                Assert.Equal(typeof(BookingCreatedEvent).FullName, pendingMessage.EventType);
                Assert.Null(pendingMessage.ProcessedAtUtc);
                Assert.Null(pendingMessage.DeadLetteredAtUtc);
                Assert.Contains(booking.Id.ToString(), pendingMessage.Payload);
            }

            Assert.True(await ProcessOutboxBatchAsync(apiFactory, cts.Token) >= 1);

            var delivered = await tenantAReceivedMessages.Reader.ReadAsync(cts.Token);
            AssertBookingCreatedEvent(delivered, tenantAId, booking, resource, createdEvent,
                customerEmail, startUtc, endUtc);

            var leakedMessage = await ReadWithinAsync(
                tenantBReceivedMessages.Reader,
                TimeSpan.FromMilliseconds(350),
                cts.Token);
            Assert.True(
                leakedMessage is null,
                $"Tenant B received Tenant A's event: {leakedMessage?.GetRawText()}");
            Assert.Equal(HubConnectionState.Connected, tenantBConnection.State);

            await using var assertScope = apiFactory.Services.CreateAsyncScope();
            var assertDb = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var processedMessage = await assertDb.OutboxMessages
                .IgnoreQueryFilters()
                .SingleAsync(message => message.Id == createdEvent.EventId, cts.Token);

            Assert.NotNull(processedMessage.ProcessedAtUtc);
        }
        finally
        {
            await DeleteBookingOutboxDataAsync(apiFactory, booking, resource, createdEvent);
        }
    }

    [Fact]
    public async Task OutboxBroadcast_OnInstance1_DeliversThroughRedisBackplane_ToTenantClientOnInstance2()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var tenantAId = Guid.NewGuid();
        var tenantBId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var startUtc = now.AddDays(1);
        var endUtc = startUtc.AddHours(1);
        const string customerEmail = "customer@example.com";

        var tenantAReceivedMessages = Channel.CreateUnbounded<JsonElement>();
        var tenantBReceivedMessages = Channel.CreateUnbounded<JsonElement>();
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningSecret));

        await using var redis = new RedisBuilder("redis:7-alpine").Build();
        await redis.StartAsync(cts.Token);

        await using var apiInstance1 = CreateApiFactory(factory, signingKey, redis.GetConnectionString());
        await using var apiInstance2 = CreateApiFactory(factory, signingKey, redis.GetConnectionString());

        var instance1Manager = apiInstance1.Services.GetRequiredService<HubLifetimeManager<BookingsHub>>();
        var instance2Manager = apiInstance2.Services.GetRequiredService<HubLifetimeManager<BookingsHub>>();
        Assert.Contains("RedisHubLifetimeManager", instance1Manager.GetType().Name);
        Assert.Contains("RedisHubLifetimeManager", instance2Manager.GetType().Name);

        await using var tenantAConnection = await ConnectTenantClientAsync(
            apiInstance2,
            tenantAId,
            signingKey,
            message => tenantAReceivedMessages.Writer.TryWrite(message),
            cts.Token);
        await using var tenantBConnection = await ConnectTenantClientAsync(
            apiInstance2,
            tenantBId,
            signingKey,
            message => tenantBReceivedMessages.Writer.TryWrite(message),
            cts.Token);

        var resource = Resource.Create(tenantAId, "Conference Room A", ResourceType.Room);
        var booking = Booking.Create(
            tenantAId,
            resource,
            customerEmail,
            idempotencyKey: $"e2e-{Guid.NewGuid():N}",
            startUtc,
            endUtc,
            now,
            autoConfirm: false);
        var createdEvent = Assert.IsType<BookingCreatedEvent>(Assert.Single(booking.DomainEvents));

        try
        {
            await using (var domainScope = apiInstance1.Services.CreateAsyncScope())
            {
                var db = domainScope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Resources.Add(resource);
                db.Bookings.Add(booking);
                await db.SaveChangesAsync(cts.Token);
            }

            await using (var verifyOutboxScope = apiInstance1.Services.CreateAsyncScope())
            {
                var db = verifyOutboxScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var pendingMessage = await db.OutboxMessages
                    .IgnoreQueryFilters()
                    .SingleAsync(message => message.Id == createdEvent.EventId, cts.Token);

                Assert.Equal(tenantAId, pendingMessage.TenantId);
                Assert.Equal(typeof(BookingCreatedEvent).FullName, pendingMessage.EventType);
                Assert.Null(pendingMessage.ProcessedAtUtc);
                Assert.Null(pendingMessage.DeadLetteredAtUtc);
                Assert.Contains(booking.Id.ToString(), pendingMessage.Payload);
            }

            Assert.True(await ProcessOutboxBatchAsync(apiInstance1, cts.Token) >= 1);

            var delivered = await tenantAReceivedMessages.Reader.ReadAsync(cts.Token);
            AssertBookingCreatedEvent(delivered, tenantAId, booking, resource, createdEvent,
                customerEmail, startUtc, endUtc);

            var leakedMessage = await ReadWithinAsync(
                tenantBReceivedMessages.Reader,
                TimeSpan.FromMilliseconds(350),
                cts.Token);
            Assert.True(
                leakedMessage is null,
                $"Tenant B received Tenant A's event: {leakedMessage?.GetRawText()}");
            Assert.Equal(HubConnectionState.Connected, tenantBConnection.State);

            await using var assertScope = apiInstance1.Services.CreateAsyncScope();
            var assertDb = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var processedMessage = await assertDb.OutboxMessages
                .IgnoreQueryFilters()
                .SingleAsync(message => message.Id == createdEvent.EventId, cts.Token);

            Assert.NotNull(processedMessage.ProcessedAtUtc);
        }
        finally
        {
            await DeleteBookingOutboxDataAsync(apiInstance1, booking, resource, createdEvent);
        }
    }

    [Fact]
    public async Task Broadcast_WhenRedisIsStopped_LeavesOutboxMessageForRetry_AndDeliversAfterRedisRestart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var tenantId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var startUtc = now.AddDays(1);
        var endUtc = startUtc.AddHours(1);
        const string customerEmail = "customer@example.com";

        var receivedMessages = Channel.CreateUnbounded<JsonElement>();
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningSecret));

        await using var redis = CreateRedisWithStableHostPort();
        await redis.StartAsync(cts.Token);
        var redisConnectionString = redis.GetConnectionString();

        await using var apiFactory = CreateApiFactory(factory, signingKey, redisConnectionString);
        var hubLifetimeManager = apiFactory.Services.GetRequiredService<HubLifetimeManager<BookingsHub>>();
        Assert.Contains("RedisHubLifetimeManager", hubLifetimeManager.GetType().Name);

        await using var hubConnection = await ConnectTenantClientAsync(
            apiFactory,
            tenantId,
            signingKey,
            message => receivedMessages.Writer.TryWrite(message),
            cts.Token);
        await WaitForTenantGroupSubscriptionAsync(redis, tenantId, cts.Token);

        var resource = Resource.Create(tenantId, "Room 101", ResourceType.Room);
        var booking = Booking.Create(
            tenantId,
            resource,
            customerEmail,
            idempotencyKey: $"outage-{Guid.NewGuid():N}",
            startUtc,
            endUtc,
            now,
            autoConfirm: false);
        var createdEvent = Assert.IsType<BookingCreatedEvent>(Assert.Single(booking.DomainEvents));

        try
        {
            await redis.StopAsync(cts.Token);

            await using (var domainScope = apiFactory.Services.CreateAsyncScope())
            {
                var db = domainScope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Resources.Add(resource);
                db.Bookings.Add(booking);
                await db.SaveChangesAsync(cts.Token);
            }

            Assert.Equal(0, await ProcessOutboxBatchAsync(apiFactory, cts.Token));

            var failedMessage = await GetOutboxMessageAsync(apiFactory, createdEvent.EventId, cts.Token);
            Assert.Null(failedMessage.ProcessedAtUtc);
            Assert.Null(failedMessage.DeadLetteredAtUtc);
            Assert.Equal(1, failedMessage.AttemptCount);
            Assert.NotNull(failedMessage.LastAttemptAtUtc);
            Assert.NotNull(failedMessage.NextAttemptAtUtc);
            Assert.True(failedMessage.NextAttemptAtUtc > failedMessage.LastAttemptAtUtc);
            Assert.Contains("500", failedMessage.LastError);

            var deliveredDuringOutage = await ReadWithinAsync(
                receivedMessages.Reader,
                TimeSpan.FromMilliseconds(350),
                cts.Token);
            Assert.True(
                deliveredDuringOutage is null,
                $"Client received an event while Redis was stopped: {deliveredDuringOutage?.GetRawText()}");
            Assert.Equal(HubConnectionState.Connected, hubConnection.State);

            await redis.StartAsync(cts.Token);
            Assert.Equal(redisConnectionString, redis.GetConnectionString());
            await WaitForTenantGroupSubscriptionAsync(redis, tenantId, cts.Token);

            var processedMessage = await ProcessOutboxUntilProcessedAsync(
                apiFactory,
                createdEvent.EventId,
                cts.Token);

            var delivered = await receivedMessages.Reader.ReadAsync(cts.Token);
            AssertBookingCreatedEvent(delivered, tenantId, booking, resource, createdEvent,
                customerEmail, startUtc, endUtc);

            var duplicateMessage = await ReadWithinAsync(
                receivedMessages.Reader,
                TimeSpan.FromMilliseconds(350),
                cts.Token);
            Assert.True(
                duplicateMessage is null,
                $"Client received the event more than once: {duplicateMessage?.GetRawText()}");

            Assert.NotNull(processedMessage.ProcessedAtUtc);
            Assert.Null(processedMessage.DeadLetteredAtUtc);
            Assert.InRange(processedMessage.AttemptCount, 1, 4);
            Assert.Null(processedMessage.NextAttemptAtUtc);
            Assert.Null(processedMessage.LastError);
        }
        finally
        {
            await DeleteBookingOutboxDataAsync(apiFactory, booking, resource, createdEvent);
        }
    }

    [Fact]
    public async Task WorkerCycle_BroadcastsOutboxMessage_ToTenantSignalRClient()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        const string eventType = "BookingUpdated";
        const string expectedPayload = """{"bookingId":"bk-101","status":"Confirmed"}""";
        var receivedMessages = Channel.CreateUnbounded<JsonElement>();
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningSecret));

        await using var apiFactory = CreateApiFactory(factory, signingKey);
        await using var hubConnection = await ConnectTenantClientAsync(
            apiFactory,
            tenantId,
            signingKey,
            message => receivedMessages.Writer.TryWrite(message),
            cts.Token);

        await using (var seedScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                TenantId = tenantId,
                EventType = eventType,
                Payload = expectedPayload,
                OccurredAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(cts.Token);
        }

        try
        {
            var processedCount = await ProcessOutboxBatchAsync(apiFactory, cts.Token);
            Assert.Equal(1, processedCount);

            var delivered = await receivedMessages.Reader.ReadAsync(cts.Token);
            Assert.Equal(messageId, delivered.GetProperty("outboxMessageId").GetGuid());
            Assert.Equal(eventType, delivered.GetProperty("eventType").GetString());
            Assert.Equal(tenantId.ToString(), delivered.GetProperty("tenantId").GetString());

            var deliveredPayload = delivered.GetProperty("payload");
            using var expectedPayloadDocument = JsonDocument.Parse(expectedPayload);
            Assert.True(JsonElement.DeepEquals(expectedPayloadDocument.RootElement, deliveredPayload));

            await using var verifyScope = apiFactory.Services.CreateAsyncScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var updated = await verifyDb.OutboxMessages
                .IgnoreQueryFilters()
                .SingleAsync(message => message.Id == messageId, cts.Token);

            Assert.NotNull(updated.ProcessedAtUtc);
            Assert.Equal(0, updated.AttemptCount);
            Assert.Null(updated.LastAttemptAtUtc);
            Assert.Null(updated.NextAttemptAtUtc);
            Assert.Null(updated.LastError);
            Assert.Null(updated.DeadLetteredAtUtc);
        }
        finally
        {
            await using var cleanupScope = apiFactory.Services.CreateAsyncScope();
            var cleanupDb = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await cleanupDb.OutboxMessages
                .Where(message => message.Id == messageId)
                .ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private static WebApplicationFactory<Program> CreateApiFactory(
        BookingEngineWebAppFactory factory,
        SymmetricSecurityKey signingKey,
        string? redisConnectionString = null)
    {
        return factory.WithWebHostBuilder(builder =>
        {
            if (redisConnectionString is not null)
            {
                builder.UseSetting("ConnectionStrings:redis", redisConnectionString);
            }

            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["InternalBroadcast:ApiKey"] = TestApiKey
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = signingKey,
                        ValidateIssuer = true,
                        ValidIssuer = JwtIssuer,
                        ValidateAudience = true,
                        ValidAudience = JwtAudience,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero
                    };
                });
            });
        });
    }

    private static RedisContainer CreateRedisWithStableHostPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var hostPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        return new RedisBuilder("redis:7-alpine")
            .WithPortBinding(hostPort, RedisBuilder.RedisPort)
            .Build();
    }

    private static async Task WaitForTenantGroupSubscriptionAsync(
        RedisContainer redis,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var groupName = BookingsHub.GetTenantGroupName(tenantId);
        var channelPattern = $"*:group:{groupName}";

        try
        {
            while (true)
            {
                var result = await redis.ExecAsync(
                    ["redis-cli", "PUBSUB", "CHANNELS", channelPattern],
                    cancellationToken);
                if (result.ExitCode == 0 && result.Stdout.Contains(groupName, StringComparison.Ordinal))
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The API host did not subscribe to the Redis channel for group '{groupName}'.",
                exception);
        }
    }

    private static async Task<OutboxMessage> GetOutboxMessageAsync(
        WebApplicationFactory<Program> apiFactory,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var scope = apiFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.OutboxMessages
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleAsync(message => message.Id == messageId, cancellationToken);
    }

    private static async Task<OutboxMessage> ProcessOutboxUntilProcessedAsync(
        WebApplicationFactory<Program> apiFactory,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await ProcessOutboxBatchAsync(apiFactory, cancellationToken);

            var message = await GetOutboxMessageAsync(apiFactory, messageId, cancellationToken);
            Assert.True(
                message.DeadLetteredAtUtc is null,
                $"Outbox message was dead-lettered after {message.AttemptCount} attempts: {message.LastError}");
            if (message.ProcessedAtUtc is not null)
            {
                return message;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    private static void AssertBookingCreatedEvent(
        JsonElement delivered,
        Guid tenantId,
        Booking booking,
        Resource resource,
        BookingCreatedEvent createdEvent,
        string customerEmail,
        DateTime startUtc,
        DateTime endUtc)
    {
        Assert.Equal(createdEvent.EventId, delivered.GetProperty("outboxMessageId").GetGuid());
        Assert.Equal(typeof(BookingCreatedEvent).FullName, delivered.GetProperty("eventType").GetString());
        Assert.Equal(tenantId.ToString(), delivered.GetProperty("tenantId").GetString());

        var deliveredEvent = delivered.GetProperty("payload").Deserialize<BookingCreatedEvent>(EventJsonOptions);
        Assert.NotNull(deliveredEvent);
        Assert.Equal(createdEvent.EventId, deliveredEvent.EventId);
        Assert.Equal(tenantId, deliveredEvent.TenantId);
        Assert.Equal(booking.Id, deliveredEvent.BookingId);
        Assert.Equal(resource.Id, deliveredEvent.ResourceId);
        Assert.Equal(customerEmail, deliveredEvent.CustomerEmail);
        Assert.Equal(startUtc, deliveredEvent.StartUtc);
        Assert.Equal(endUtc, deliveredEvent.EndUtc);
    }

    private static async Task DeleteBookingOutboxDataAsync(
        WebApplicationFactory<Program> apiFactory,
        Booking booking,
        Resource resource,
        BookingCreatedEvent createdEvent)
    {
        await using var cleanupScope = apiFactory.Services.CreateAsyncScope();
        var cleanupDb = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await cleanupDb.Bookings
            .IgnoreQueryFilters()
            .Where(item => item.Id == booking.Id)
            .ExecuteDeleteAsync(CancellationToken.None);
        await cleanupDb.Resources
            .IgnoreQueryFilters()
            .Where(item => item.Id == resource.Id)
            .ExecuteDeleteAsync(CancellationToken.None);
        await cleanupDb.OutboxMessages
            .IgnoreQueryFilters()
            .Where(message => message.Id == createdEvent.EventId)
            .ExecuteDeleteAsync(CancellationToken.None);
    }

    private static async Task<HubConnection> ConnectTenantClientAsync(
        WebApplicationFactory<Program> apiFactory,
        Guid tenantId,
        SymmetricSecurityKey signingKey,
        Action<JsonElement> onMessage,
        CancellationToken cancellationToken)
    {
        var userId = Guid.NewGuid();
        await TestIdentity.SeedMembershipAsync(apiFactory.Services, tenantId, userId, cancellationToken: cancellationToken);
        var accessToken = TestIdentity.CreateAccessToken(userId, tenantId, signingKey: signingKey);
        var hubUrl = new Uri(apiFactory.Server.BaseAddress, "/hubs/bookings");
        var hubConnection = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
                options.HttpMessageHandlerFactory = _ => apiFactory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();

        hubConnection.On<JsonElement>(BookingsHub.ClientEventName, message => onMessage(message.Clone()));
        await hubConnection.StartAsync(cancellationToken);
        await hubConnection.InvokeAsync("JoinTenantGroup", tenantId.ToString(), cancellationToken);
        return hubConnection;
    }

    private static async Task<int> ProcessOutboxBatchAsync(
        WebApplicationFactory<Program> apiFactory,
        CancellationToken cancellationToken)
    {
        using var apiHttpClient = apiFactory.CreateClient();
        var broadcaster = new ApiOutboxBroadcaster(
            apiHttpClient,
            Options.Create(new InternalBroadcastOptions { ApiKey = TestApiKey }));
        var worker = new OutboxProcessorWorker(
            apiFactory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OutboxWorkerOptions()),
            NullLogger<OutboxProcessorWorker>.Instance,
            broadcaster);
        var processBatch = typeof(OutboxProcessorWorker).GetMethod(
            "ProcessBatchAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Outbox worker batch method was not found.");

        return await (Task<int>)processBatch.Invoke(worker, [cancellationToken])!;
    }

    private static async Task<JsonElement?> ReadWithinAsync(
        ChannelReader<JsonElement> reader,
        TimeSpan observationWindow,
        CancellationToken cancellationToken)
    {
        using var observationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        observationCts.CancelAfter(observationWindow);

        try
        {
            return await reader.ReadAsync(observationCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}