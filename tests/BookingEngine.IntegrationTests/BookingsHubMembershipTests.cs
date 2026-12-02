using System.Text.Json;
using BookingEngine.Api.Hubs;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace BookingEngine.IntegrationTests;

[Collection(BookingEngineTestCollection.Name)]
public sealed class BookingsHubMembershipTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task JoinTenantGroup_RejectsNonMemberAndInactiveMember()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tenantId = Guid.NewGuid();
        var nonMemberId = Guid.NewGuid();
        await using var nonMemberConnection = CreateConnection(nonMemberId, tenantId);
        await nonMemberConnection.StartAsync(cancellationSource.Token);

        await Assert.ThrowsAsync<HubException>(() => nonMemberConnection.InvokeAsync(
            "JoinTenantGroup",
            tenantId.ToString(),
            cancellationSource.Token));

        var inactiveUserId = Guid.NewGuid();
        await TestIdentity.SeedMembershipAsync(
            factory.Services,
            tenantId,
            inactiveUserId,
            isActive: false,
            cancellationToken: cancellationSource.Token);
        await using var inactiveConnection = CreateConnection(inactiveUserId, tenantId);
        await inactiveConnection.StartAsync(cancellationSource.Token);

        await Assert.ThrowsAsync<HubException>(() => inactiveConnection.InvokeAsync(
            "JoinTenantGroup",
            tenantId.ToString(),
            cancellationSource.Token));
    }

    [Fact]
    public async Task JoinTenantGroup_RejectsTenantNotInTokenClaims()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var claimedTenantId = Guid.NewGuid();
        var requestedTenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await TestIdentity.SeedMembershipAsync(factory.Services, claimedTenantId, userId, cancellationToken: cancellationSource.Token);
        await using var connection = CreateConnection(userId, claimedTenantId);
        await connection.StartAsync(cancellationSource.Token);

        await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(
            "JoinTenantGroup",
            requestedTenantId.ToString(),
            cancellationSource.Token));
    }

    [Fact]
    public async Task JoinTenantGroup_RechecksMembershipAfterDeactivation()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await TestIdentity.SeedMembershipAsync(factory.Services, tenantId, userId, cancellationToken: cancellationSource.Token);
        await using var connection = CreateConnection(userId, tenantId);
        await connection.StartAsync(cancellationSource.Token);

        await connection.InvokeAsync("JoinTenantGroup", tenantId.ToString(), cancellationSource.Token);
        await TestIdentity.SeedMembershipAsync(
            factory.Services,
            tenantId,
            userId,
            isActive: false,
            cancellationToken: cancellationSource.Token);

        await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(
            "JoinTenantGroup",
            tenantId.ToString(),
            cancellationSource.Token));
    }

    [Fact]
    public async Task JoinTenantGroup_RejectsMalformedTenantId()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        await using var connection = CreateConnection(userId, tenantId);
        await connection.StartAsync(cancellationSource.Token);

        await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(
            "JoinTenantGroup",
            "not-a-guid",
            cancellationSource.Token));
    }

    [Fact]
    public async Task PublishBookingUpdate_IsNotCallableAndDeliversNothing()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await TestIdentity.SeedMembershipAsync(factory.Services, tenantId, userId, cancellationToken: cancellationSource.Token);
        await using var connection = CreateConnection(userId, tenantId);
        var receivedMessage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<JsonElement>(BookingsHub.ClientEventName, _ => receivedMessage.TrySetResult());
        await connection.StartAsync(cancellationSource.Token);
        await connection.InvokeAsync("JoinTenantGroup", tenantId.ToString(), cancellationSource.Token);

        await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(
            "PublishBookingUpdate",
            new { tenantId, bookingId = Guid.NewGuid(), status = "Confirmed" },
            cancellationSource.Token));
        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationSource.Token);

        Assert.False(receivedMessage.Task.IsCompleted);
    }

    private HubConnection CreateConnection(Guid userId, Guid tokenTenantId)
    {
        var token = TestIdentity.CreateAccessToken(userId, tokenTenantId);
        var hubUrl = new Uri(factory.Server.BaseAddress, "/hubs/bookings");
        return new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();
    }
}