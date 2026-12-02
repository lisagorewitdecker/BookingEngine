using BookingEngine.Api.Common.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace BookingEngine.Api.Hubs;

/// <summary>
/// BookingsHub enforces tenant isolation through authentication claims and active membership checks.
/// Clients can join tenant groups only when the token names the tenant and an active membership row exists.
/// </summary>
[Authorize]
public sealed class BookingsHub : Hub
{
    // Event name that browser/clients subscribe to.
    public const string ClientEventName = "BookingUpdated";

    // Helper to generate deterministic tenant group name
    public static string GetTenantGroupName(Guid tenantId) => $"tenant:{tenantId}";

    private readonly IAuthorizationService _authorizationService;

    public BookingsHub(IAuthorizationService authorizationService)
    {
        _authorizationService = authorizationService ?? throw new ArgumentNullException(nameof(authorizationService));
    }

    /// <summary>
    /// Normalizes and validates a tenant ID string.
    /// </summary>
    private static string NormalizeTenantId(string? tenantId)
    {
        return string.IsNullOrWhiteSpace(tenantId) ? string.Empty : tenantId.Trim();
    }

    public override async Task OnConnectedAsync()
    {
        var requestedTenant = NormalizeTenantId(Context.GetHttpContext()?.Request.Query["tenantId"].ToString());
        if (!string.IsNullOrEmpty(requestedTenant))
        {
            if (!Guid.TryParse(requestedTenant, out var tenantId) || !await IsTenantMemberAsync(tenantId))
            {
                Context.Abort();
                return;
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, GetTenantGroupName(tenantId));
        }

        await base.OnConnectedAsync();
    }

    /// <summary>
    /// Client method to explicitly join a tenant group after checking the active membership row.
    /// </summary>
    public async Task JoinTenantGroup(string tenantId)
    {
        var normalized = NormalizeTenantId(tenantId);
        if (string.IsNullOrEmpty(normalized))
            throw new HubException("A valid tenant ID is required.");

        if (!Guid.TryParse(normalized, out var parsedTenantId) || !await IsTenantMemberAsync(parsedTenantId))
            throw new HubException("User is not an active member of the requested tenant.");

        await Groups.AddToGroupAsync(Context.ConnectionId, GetTenantGroupName(parsedTenantId));
    }

    private async Task<bool> IsTenantMemberAsync(Guid tenantId)
    {
        var result = await _authorizationService.AuthorizeAsync(
            Context.User!,
            tenantId,
            AuthorizationPolicies.TenantMember);
        return result.Succeeded;
    }

    /// <summary>
    /// Client method to leave a tenant group.
    /// Silently succeeds if the tenant ID is invalid; prevents exceptions during cleanup.
    /// </summary>
    public async Task LeaveTenantGroup(string tenantId)
    {
        var normalized = NormalizeTenantId(tenantId);
        if (Guid.TryParse(normalized, out var parsedTenantId))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, GetTenantGroupName(parsedTenantId));
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var requestedTenant = NormalizeTenantId(Context.GetHttpContext()?.Request.Query["tenantId"].ToString());

        if (Guid.TryParse(requestedTenant, out var tenantId))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, GetTenantGroupName(tenantId));
        }

        await base.OnDisconnectedAsync(exception);
    }
}
