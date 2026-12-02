namespace BookingEngine.Api.Common.Tenancy;

/// <summary>
/// Service for verifying user tenant membership.
/// Used by SignalR hubs and other features to validate that a user belongs to a requested tenant.
/// Supports both JWT claim-based lookup (fast) and database verification (dynamic).
/// </summary>
public interface ITenantMembershipService
{
    /// <summary>
    /// Gets all authorized tenant IDs for the current user based on JWT claims.
    /// Fast operation; suitable for caching per request.
    /// </summary>
    /// <param name="user">The authenticated user's claims principal.</param>
    /// <returns>A HashSet of authorized tenant IDs (as strings), or empty if none found.</returns>
    HashSet<string> GetAuthorizedTenantsFromClaims(System.Security.Claims.ClaimsPrincipal? user);

    /// <summary>
    /// Verifies that a user (identified by their user ID claim) belongs to a specific tenant.
    /// Performs a database lookup for dynamic membership verification.
    /// Call this if membership can change while a token is active, or if you need authoritative confirmation.
    /// </summary>
    /// <param name="tenantId">The tenant ID to verify membership for.</param>
    /// <param name="userId">The user ID (extracted from claims) to verify.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the user belongs to the tenant; false otherwise.</returns>
    Task<bool> IsUserMemberOfTenantAsync(Guid tenantId, string userId, CancellationToken cancellationToken = default);

    Task<string?> GetActiveMembershipRoleAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that a user (identified by their user ID claim) belongs to a specific tenant.
    /// Uses claims only; performs no database query. Faster but may be stale.
    /// </summary>
    /// <param name="user">The authenticated user's claims principal.</param>
    /// <param name="tenantId">The tenant ID (as string) to verify membership for.</param>
    /// <returns>True if the user belongs to the tenant according to claims; false otherwise.</returns>
    bool IsUserMemberOfTenantByClaimsOnly(System.Security.Claims.ClaimsPrincipal? user, string tenantId);
}
