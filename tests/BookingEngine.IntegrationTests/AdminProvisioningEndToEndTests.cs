using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Contracts;
using BookingEngine.Api.Features.Admin.Availability;
using BookingEngine.Api.Features.Admin.Members;
using BookingEngine.Api.Features.Admin.Resources;
using BookingEngine.Api.Features.Admin.Tenants;
using BookingEngine.Api.Features.Admin.Tokens;
using BookingEngine.Api.Features.Availability.GetAvailableSlots;
using BookingEngine.Api.Hubs;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace BookingEngine.IntegrationTests;

[Collection(BookingEngineTestCollection.Name)]
public sealed class AdminProvisioningEndToEndTests(BookingEngineWebAppFactory factory)
{
    private const string AdminKey = "integration-tests-admin-key-with-at-least-32-bytes";
    private const string InternalBroadcastKey = "integration-tests-internal-broadcast-key";

    [Fact]
    public async Task ProvisionedResourceAndAvailability_ReturnSlotsFromPublicEndpoint()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var apiFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("InternalBroadcast:ApiKey", InternalBroadcastKey));
        using var adminClient = apiFactory.CreateClient();
        adminClient.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);

        using var tenantResponse = await adminClient.PostAsJsonAsync(
            "/admin/tenants",
            new CreateTenantRequest("End-to-End Tenant", $"e2e-{Guid.NewGuid():N}", "UTC"));
        Assert.Equal(HttpStatusCode.Created, tenantResponse.StatusCode);
        var tenant = await tenantResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();
        Assert.NotNull(tenant);

        using var resourceResponse = await adminClient.PostAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources",
            new CreateResourceRequest("Provisioned Room", ResourceType.Room));
        Assert.Equal(HttpStatusCode.Created, resourceResponse.StatusCode);
        var resource = await resourceResponse.Content.ReadFromJsonAsync<CreateResourceResponse>();
        Assert.NotNull(resource);

        var targetDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7));
        using var scheduleResponse = await adminClient.PutAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources/{resource.ResourceId}/availability",
            new ReplaceAvailabilityRequest(
            [
                new AvailabilityWindowRequest(targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(17, 0))
            ]));
        Assert.Equal(HttpStatusCode.OK, scheduleResponse.StatusCode);

        using var memberResponse = await adminClient.PostAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/members",
            new UpsertMemberRequest(null, "Admin"));
        Assert.Equal(HttpStatusCode.Created, memberResponse.StatusCode);
        var member = await memberResponse.Content.ReadFromJsonAsync<UpsertMemberResponse>();
        Assert.NotNull(member);

        using var tokenResponse = await adminClient.PostAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/tokens",
            new IssueTokenRequest(member.UserId));
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var token = await tokenResponse.Content.ReadFromJsonAsync<IssueTokenResponse>();
        Assert.NotNull(token);

        var receivedMessage = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hubConnection = new HubConnectionBuilder()
            .WithUrl(new Uri(apiFactory.Server.BaseAddress, $"/hubs/bookings?tenantId={tenant.TenantId}"), options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(token.AccessToken);
                options.HttpMessageHandlerFactory = _ => apiFactory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();
        hubConnection.On<JsonElement>(BookingsHub.ClientEventName, message => receivedMessage.TrySetResult(message.Clone()));
        await hubConnection.StartAsync(cancellationSource.Token);
        await hubConnection.InvokeAsync("JoinTenantGroup", tenant.TenantId.ToString(), cancellationSource.Token);

        using var broadcastClient = apiFactory.CreateClient();
        broadcastClient.DefaultRequestHeaders.Add("X-Internal-Outbox-Key", InternalBroadcastKey);
        var payload = JsonSerializer.SerializeToElement(new { resourceId = resource.ResourceId, status = "Confirmed" });
        var broadcastRequest = new OutboxBroadcastRequest(
            Guid.NewGuid(),
            BookingsHub.ClientEventName,
            DateTimeOffset.UtcNow,
            tenant.TenantId.ToString(),
            payload);
        using var broadcastResponse = await broadcastClient.PostAsJsonAsync(
            "/internal/outbox/broadcast",
            broadcastRequest,
            cancellationSource.Token);
        Assert.Equal(HttpStatusCode.Accepted, broadcastResponse.StatusCode);

        var delivered = await receivedMessage.Task.WaitAsync(cancellationSource.Token);
        Assert.Equal(broadcastRequest.OutboxMessageId, delivered.GetProperty("outboxMessageId").GetGuid());

        using var publicClient = apiFactory.CreateClient();
        publicClient.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.TenantId.ToString());
        using var slotsResponse = await publicClient.GetAsync(
            $"/api/availability/slots?resourceId={resource.ResourceId}&date={targetDate:yyyy-MM-dd}");

        Assert.Equal(HttpStatusCode.OK, slotsResponse.StatusCode);
        var slots = await slotsResponse.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(slots);
        Assert.NotEmpty(slots.Slots);

        using var invalidScheduleResponse = await adminClient.PutAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources/{resource.ResourceId}/availability",
            new ReplaceAvailabilityRequest(
            [
                new AvailabilityWindowRequest(targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(12, 0)),
                new AvailabilityWindowRequest(targetDate.DayOfWeek, new TimeOnly(11, 0), new TimeOnly(17, 0))
            ]));
        Assert.Equal(HttpStatusCode.BadRequest, invalidScheduleResponse.StatusCode);

        using var slotsAfterInvalidReplacementResponse = await publicClient.GetAsync(
            $"/api/availability/slots?resourceId={resource.ResourceId}&date={targetDate:yyyy-MM-dd}");
        var slotsAfterInvalidReplacement = await slotsAfterInvalidReplacementResponse.Content
            .ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(slotsAfterInvalidReplacement);
        Assert.NotEmpty(slotsAfterInvalidReplacement.Slots);

        using var clearScheduleResponse = await adminClient.PutAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources/{resource.ResourceId}/availability",
            new ReplaceAvailabilityRequest([]));
        Assert.Equal(HttpStatusCode.OK, clearScheduleResponse.StatusCode);

        using var slotsAfterClearResponse = await publicClient.GetAsync(
            $"/api/availability/slots?resourceId={resource.ResourceId}&date={targetDate:yyyy-MM-dd}");
        var slotsAfterClear = await slotsAfterClearResponse.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(slotsAfterClear);
        Assert.Empty(slotsAfterClear.Slots);
    }
}