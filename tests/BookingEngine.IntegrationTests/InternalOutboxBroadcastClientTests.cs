extern alias worker;

using System.Net;
using System.Text.Json;
using BookingEngine.Api.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using ApiOutboxBroadcaster = worker::BookingEngine.Worker.Outbox.ApiOutboxBroadcaster;
using IOutboxBroadcaster = worker::BookingEngine.Worker.Outbox.IOutboxBroadcaster;
using InternalBroadcastOptions = worker::BookingEngine.Worker.Outbox.InternalBroadcastOptions;
using OutboxBroadcastClientServiceCollectionExtensions = worker::BookingEngine.Worker.Outbox.OutboxBroadcastClientServiceCollectionExtensions;

namespace BookingEngine.IntegrationTests;

public sealed class InternalOutboxBroadcastClientTests
{
    private const string ApiKey = "test-outbox-key";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task HostStartup_MissingOrBlankApiKey_FailsValidation(string? apiKey)
    {
        using var host = CreateWorkerHost(apiKey);

        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Theory]
    [InlineData("ftp://booking-api.example.test/")]
    [InlineData("file:///tmp/booking-api")]
    public async Task HostStartup_UnsupportedBaseUrlScheme_FailsValidation(string baseUrl)
    {
        using var host = CreateWorkerHost(ApiKey, baseUrl);

        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public async Task HostStartup_ConfiguredApiKey_Succeeds()
    {
        using var host = CreateWorkerHost(ApiKey);

        await host.StartAsync();
        await host.StopAsync();
    }

    [Theory]
    [InlineData(null, "https+http://api/")]
    [InlineData("https+http://api", "https+http://api/")]
    [InlineData("http://booking-api.example.test/", "http://booking-api.example.test/")]
    [InlineData("https://booking-api.example.test/", "https://booking-api.example.test/")]
    public async Task ClientRegistration_UsesConfiguredOrDefaultBaseAddress(
        string? configuredBaseUrl,
        string expectedBaseAddress)
    {
        using var host = CreateWorkerHost(ApiKey, configuredBaseUrl);
        var factory = host.Services.GetRequiredService<IHttpClientFactory>();

        using var client = factory.CreateClient(nameof(IOutboxBroadcaster));

        Assert.Equal(new Uri(expectedBaseAddress), client.BaseAddress);
    }

    [Fact]
    public async Task BroadcastAsync_SendsExpectedHeaderAndExistingRequestPayload()
    {
        var request = CreateRequest();
        HttpMethod? sentMethod = null;
        Uri? sentUri = null;
        string? sentApiKey = null;
        string? sentBody = null;
        using var httpClient = new HttpClient(new RecordingHandler(async (message, cancellationToken) =>
        {
            sentMethod = message.Method;
            sentUri = message.RequestUri;
            sentApiKey = message.Headers.GetValues(ApiOutboxBroadcaster.HeaderName).Single();
            sentBody = await message.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }))
        {
            BaseAddress = new Uri("https://booking-api.example.test/")
        };
        var broadcaster = new ApiOutboxBroadcaster(
            httpClient,
            Options.Create(new InternalBroadcastOptions { ApiKey = ApiKey }));

        await broadcaster.BroadcastAsync(request, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, sentMethod);
        Assert.Equal(
            new Uri("https://booking-api.example.test/internal/outbox/broadcast"),
            sentUri);
        Assert.Equal(ApiKey, sentApiKey);
        using var document = JsonDocument.Parse(sentBody!);
        var json = document.RootElement;
        Assert.Equal(request.OutboxMessageId, json.GetProperty("outboxMessageId").GetGuid());
        Assert.Equal(request.EventType, json.GetProperty("eventType").GetString());
        Assert.Equal(request.TenantId, json.GetProperty("tenantId").GetString());
        Assert.Equal(
            request.Payload.GetProperty("bookingId").GetGuid(),
            json.GetProperty("payload").GetProperty("bookingId").GetGuid());
    }

    [Fact]
    public async Task BroadcastAsync_KeepsApiKeyOnEachRequestInsteadOfSharedDefaultHeaders()
    {
        var sentApiKeys = new List<string>();
        using var httpClient = new HttpClient(new RecordingHandler((message, _) =>
        {
            sentApiKeys.Add(message.Headers.GetValues(ApiOutboxBroadcaster.HeaderName).Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        }))
        {
            BaseAddress = new Uri("https://booking-api.example.test/")
        };
        var broadcaster = new ApiOutboxBroadcaster(
            httpClient,
            Options.Create(new InternalBroadcastOptions { ApiKey = ApiKey }));

        await broadcaster.BroadcastAsync(CreateRequest(), CancellationToken.None);
        await broadcaster.BroadcastAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal(new[] { ApiKey, ApiKey }, sentApiKeys);
        Assert.False(httpClient.DefaultRequestHeaders.Contains(ApiOutboxBroadcaster.HeaderName));
    }

    [Fact]
    public async Task BroadcastAsync_NonSuccessResponse_ThrowsWithStatusCode()
    {
        using var httpClient = new HttpClient(new RecordingHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest))))
        {
            BaseAddress = new Uri("https://booking-api.example.test/")
        };
        var broadcaster = new ApiOutboxBroadcaster(
            httpClient,
            Options.Create(new InternalBroadcastOptions { ApiKey = ApiKey }));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => broadcaster.BroadcastAsync(CreateRequest(), CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task BroadcastAsync_ForwardsCancellationToken()
    {
        CancellationToken receivedToken = default;
        var handlerStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var httpClient = new HttpClient(new RecordingHandler(async (_, cancellationToken) =>
        {
            receivedToken = cancellationToken;
            handlerStarted.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }))
        {
            BaseAddress = new Uri("https://booking-api.example.test/")
        };
        var broadcaster = new ApiOutboxBroadcaster(
            httpClient,
            Options.Create(new InternalBroadcastOptions { ApiKey = ApiKey }));
        using var cancellationSource = new CancellationTokenSource();
        var broadcastTask = broadcaster.BroadcastAsync(CreateRequest(), cancellationSource.Token);
        var handlerCancellationToken = await handlerStarted.Task;
        Assert.True(handlerCancellationToken.CanBeCanceled);

        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => broadcastTask);
        Assert.True(receivedToken.IsCancellationRequested);
    }

    private static IHost CreateWorkerHost(string? apiKey, string? baseUrl = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["InternalBroadcast:ApiKey"] = apiKey,
            ["InternalBroadcast:BaseUrl"] = baseUrl
        });
        OutboxBroadcastClientServiceCollectionExtensions.AddInternalOutboxBroadcastClient(
            builder.Services,
            builder.Configuration);
        return builder.Build();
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

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return sendAsync(request, cancellationToken);
        }
    }
}