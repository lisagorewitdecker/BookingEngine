extern alias worker;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BookingEngine.Api.Contracts;
using BookingEngine.Api.Features.Outbox;
using BookingEngine.Api.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

using ApiOutboxBroadcaster = worker::BookingEngine.Worker.Outbox.ApiOutboxBroadcaster;
using InternalBroadcastOptions = worker::BookingEngine.Worker.Outbox.InternalBroadcastOptions;

namespace BookingEngine.IntegrationTests;

public sealed class OutboxBroadcastEndpointTests
{
    private const string ApiKeyHeaderName = "X-Internal-Outbox-Key";
    private const string ConfiguredApiKey = "test-internal-broadcast-key";

    [Theory]
    [InlineData(ConfiguredApiKey, null)]
    [InlineData(ConfiguredApiKey, "incorrect-key")]
    [InlineData(null, ConfiguredApiKey)]
    public async Task PostBroadcast_InvalidOrUnconfiguredKey_ReturnsUnauthorizedWithoutBroadcast(
        string? configuredApiKey,
        string? suppliedApiKey)
    {
        var (app, hubClients, _) = await CreateAppAsync(configuredApiKey);
        await using var _ = app;
        using var client = app.GetTestClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/outbox/broadcast")
        {
            Content = JsonContent.Create(CreateRequest())
        };
        if (suppliedApiKey is not null)
        {
            request.Headers.Add(ApiKeyHeaderName, suppliedApiKey);
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        hubClients.DidNotReceive().Group(Arg.Any<string>());
    }

    [Fact]
    public async Task PostBroadcast_ValidKey_ReturnsAcceptedAndInvokesTenantGroup()
    {
        var (app, hubClients, targetClients) = await CreateAppAsync(ConfiguredApiKey);
        await using var _ = app;
        using var client = app.GetTestClient();

        string? sentMethod = null;
        object?[]? sentArguments = null;
        targetClients.SendCoreAsync(
                Arg.Any<string>(),
                Arg.Any<object?[]>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                sentMethod = callInfo.ArgAt<string>(0);
                sentArguments = callInfo.ArgAt<object?[]>(1);
                return Task.CompletedTask;
            });

        var request = CreateRequest();
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/outbox/broadcast")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add(ApiKeyHeaderName, ConfiguredApiKey);

        using var response = await client.SendAsync(httpRequest);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        hubClients.Received(1).Group(BookingsHub.GetTenantGroupName(Guid.Parse(request.TenantId!)));
        await targetClients.Received(1).SendCoreAsync(
            BookingsHub.ClientEventName,
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
        Assert.Equal(BookingsHub.ClientEventName, sentMethod);
        var sentArgument = Assert.Single(sentArguments!)
            ?? throw new InvalidOperationException("SignalR invocation payload was null");
        var payload = Assert.IsType<JsonElement>(GetPayloadProperty(sentArgument));
        Assert.Equal(request.OutboxMessageId, GetOutboxMessageId(sentArgument));
        Assert.Equal(request.TenantId, GetTenantId(sentArgument));
        Assert.Equal(
            request.Payload.GetProperty("bookingId").GetGuid(),
            payload.GetProperty("bookingId").GetGuid());
    }

    [Fact]
    public async Task PostBroadcast_InvalidPayloadWithValidKey_ReturnsBadRequestWithoutBroadcast()
    {
        var (app, hubClients, _) = await CreateAppAsync(ConfiguredApiKey);
        await using var _ = app;
        using var client = app.GetTestClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/outbox/broadcast")
        {
            Content = JsonContent.Create(CreateRequest() with { EventType = string.Empty })
        };
        request.Headers.Add(ApiKeyHeaderName, ConfiguredApiKey);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        hubClients.DidNotReceive().Group(Arg.Any<string>());
    }

    [Fact]
    public async Task TypedWorkerClient_ValidKey_BroadcastsToTenantGroup()
    {
        var (app, hubClients, targetClients) = await CreateAppAsync(ConfiguredApiKey);
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = CreateRequest();
        var broadcaster = new ApiOutboxBroadcaster(
            client,
            Options.Create(new InternalBroadcastOptions { ApiKey = ConfiguredApiKey }));

        await broadcaster.BroadcastAsync(request, CancellationToken.None);

        hubClients.Received(1).Group(BookingsHub.GetTenantGroupName(Guid.Parse(request.TenantId!)));
        await targetClients.Received(1).SendCoreAsync(
            BookingsHub.ClientEventName,
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TypedWorkerClient_WrongKey_ReceivesUnauthorizedWithoutBroadcast()
    {
        var (app, hubClients, _) = await CreateAppAsync(ConfiguredApiKey);
        await using var _ = app;
        using var client = app.GetTestClient();
        var broadcaster = new ApiOutboxBroadcaster(
            client,
            Options.Create(new InternalBroadcastOptions { ApiKey = "incorrect-key" }));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => broadcaster.BroadcastAsync(CreateRequest(), CancellationToken.None));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        hubClients.DidNotReceive().Group(Arg.Any<string>());
    }

    private static OutboxBroadcastRequest CreateRequest()
    {
        return new OutboxBroadcastRequest(
            Guid.NewGuid(),
            "BookingChanged",
            DateTimeOffset.UtcNow,
            Guid.NewGuid().ToString(),
            JsonSerializer.SerializeToElement(new { bookingId = Guid.NewGuid() }));
    }

    private static object? GetPayloadProperty(object payload)
    {
        return payload.GetType().GetProperty("Payload")?.GetValue(payload);
    }

    private static Guid GetOutboxMessageId(object payload)
    {
        return (Guid)payload.GetType().GetProperty("OutboxMessageId")!.GetValue(payload)!;
    }

    private static string? GetTenantId(object payload)
    {
        return (string?)payload.GetType().GetProperty("TenantId")!.GetValue(payload);
    }

    private static async Task<(WebApplication App, IHubClients HubClients, IClientProxy TargetClients)> CreateAppAsync(
        string? configuredApiKey)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["InternalBroadcast:ApiKey"] = configuredApiKey
        });

        var hubContext = Substitute.For<IHubContext<BookingsHub>>();
        var hubClients = Substitute.For<IHubClients>();
        var targetClients = Substitute.For<IClientProxy>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Group(Arg.Any<string>()).Returns(targetClients);
        builder.Services.AddSingleton(hubContext);

        var app = builder.Build();
        app.MapOutboxBroadcastEndpoints();
        await app.StartAsync();
        return (app, hubClients, targetClients);
    }
}