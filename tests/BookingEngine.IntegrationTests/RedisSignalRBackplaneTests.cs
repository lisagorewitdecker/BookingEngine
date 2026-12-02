extern alias worker;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BookingEngine.Api.Contracts;
using BookingEngine.Api.Hubs;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.Redis;

using ApiOutboxBroadcaster = worker::BookingEngine.Worker.Outbox.ApiOutboxBroadcaster;
using InternalBroadcastOptions = worker::BookingEngine.Worker.Outbox.InternalBroadcastOptions;

namespace BookingEngine.IntegrationTests;

[Collection("Outbox worker recovery")]
public sealed class RedisSignalRBackplaneTests(BookingEngineWebAppFactory factory)
{
    private const string TestApiKey = "integration-test-internal-broadcast-key";
    private const string JwtIssuer = "booking-engine-integration-tests";
    private const string JwtAudience = "booking-engine-integration-test-client";
    private const string JwtSigningSecret = "integration-tests-only-signing-key-with-32-bytes";

    [Fact]
    public async Task BroadcastOnAnotherApiHost_ReachesOnlyTheAuthorizedTenantClient()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var targetTenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningSecret));
        var receivedMessages = Channel.CreateUnbounded<JsonElement>();
        var localBroadcastMessage = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var otherTenantReceivedMessage = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var redis = new RedisBuilder("redis:7-alpine").Build();
        await redis.StartAsync(cts.Token);

        await using var connectedApi = CreateApiFactory(redis.GetConnectionString(), signingKey);
        await using var broadcastingApi = CreateApiFactory(redis.GetConnectionString(), signingKey);
        using var apiHttpClient = broadcastingApi.CreateClient();

        var targetUserId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        await TestIdentity.SeedMembershipAsync(connectedApi.Services, targetTenantId, targetUserId, cancellationToken: cts.Token);
        await TestIdentity.SeedMembershipAsync(connectedApi.Services, otherTenantId, otherUserId, cancellationToken: cts.Token);

        var connectedApiManager = connectedApi.Services.GetRequiredService<HubLifetimeManager<BookingsHub>>();
        var broadcastingApiManager = broadcastingApi.Services.GetRequiredService<HubLifetimeManager<BookingsHub>>();
        Assert.Contains("RedisHubLifetimeManager", connectedApiManager.GetType().Name);
        Assert.Contains("RedisHubLifetimeManager", broadcastingApiManager.GetType().Name);

        await using var targetConnection = CreateMemberHubConnection(connectedApi, targetTenantId, targetUserId);
        await using var otherTenantConnection = CreateMemberHubConnection(connectedApi, otherTenantId, otherUserId);
        await using var localBroadcastConnection = CreateMemberHubConnection(broadcastingApi, targetTenantId, targetUserId);

        targetConnection.On<JsonElement>("BookingUpdated", message =>
        {
            receivedMessages.Writer.TryWrite(message.Clone());
        });
        otherTenantConnection.On<JsonElement>("BookingUpdated", message =>
        {
            otherTenantReceivedMessage.TrySetResult(message.Clone());
        });
        localBroadcastConnection.On<JsonElement>("BookingUpdated", message =>
        {
            localBroadcastMessage.TrySetResult(message.Clone());
        });

        await targetConnection.StartAsync(cts.Token);
        await targetConnection.InvokeAsync("JoinTenantGroup", targetTenantId.ToString(), cts.Token);
        await otherTenantConnection.StartAsync(cts.Token);
        await otherTenantConnection.InvokeAsync("JoinTenantGroup", otherTenantId.ToString(), cts.Token);
        await localBroadcastConnection.StartAsync(cts.Token);
        await localBroadcastConnection.InvokeAsync("JoinTenantGroup", targetTenantId.ToString(), cts.Token);

        var expectedPayload = JsonSerializer.SerializeToElement(new
        {
            bookingId = Guid.NewGuid(),
            status = "Confirmed"
        });
        var request = new OutboxBroadcastRequest(
            Guid.NewGuid(),
            "BookingUpdated",
            DateTimeOffset.UtcNow,
            targetTenantId.ToString(),
            expectedPayload);
        var broadcaster = new ApiOutboxBroadcaster(
            apiHttpClient,
            Options.Create(new InternalBroadcastOptions { ApiKey = TestApiKey }));

        await broadcaster.BroadcastAsync(request, cts.Token);

        var locallyDelivered = await localBroadcastMessage.Task.WaitAsync(cts.Token);
        Assert.Equal(request.OutboxMessageId, locallyDelivered.GetProperty("outboxMessageId").GetGuid());

        var delivered = await receivedMessages.Reader.ReadAsync(cts.Token);
        Assert.Equal(request.OutboxMessageId, delivered.GetProperty("outboxMessageId").GetGuid());
        Assert.Equal(request.EventType, delivered.GetProperty("eventType").GetString());
        Assert.Equal(targetTenantId.ToString(), delivered.GetProperty("tenantId").GetString());
        Assert.True(JsonElement.DeepEquals(expectedPayload, delivered.GetProperty("payload")));

        await Task.Delay(TimeSpan.FromMilliseconds(250), cts.Token);
        Assert.False(otherTenantReceivedMessage.Task.IsCompleted);

        var otherTenantRequest = request with
        {
            OutboxMessageId = Guid.NewGuid(),
            TenantId = otherTenantId.ToString()
        };
        await broadcaster.BroadcastAsync(otherTenantRequest, cts.Token);
        var otherTenantDelivered = await otherTenantReceivedMessage.Task.WaitAsync(cts.Token);
        Assert.Equal(otherTenantRequest.OutboxMessageId, otherTenantDelivered.GetProperty("outboxMessageId").GetGuid());
        Assert.Equal(otherTenantId.ToString(), otherTenantDelivered.GetProperty("tenantId").GetString());
    }

    private WebApplicationFactory<Program> CreateApiFactory(
        string redisConnectionString,
        SymmetricSecurityKey signingKey)
    {
        return factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("InternalBroadcast:ApiKey", TestApiKey);
            builder.UseSetting("ConnectionStrings:redis", redisConnectionString);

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

    private static HubConnection CreateMemberHubConnection(
        WebApplicationFactory<Program> apiFactory,
        Guid tenantId,
        Guid userId)
    {
        var accessToken = TestIdentity.CreateAccessToken(userId, tenantId);
        var hubUrl = new Uri(apiFactory.Server.BaseAddress, "/hubs/bookings");

        return new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
                options.HttpMessageHandlerFactory = _ => apiFactory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();
    }
}