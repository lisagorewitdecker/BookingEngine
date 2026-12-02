using System.Security.Claims;
using System.Text.Json;
using BookingEngine.Api.Common.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Common.Tenancy;

/// <summary>
/// Default implementation of ITenantMembershipService.
/// Verifies user membership in tenants using claims and database queries.
/// </summary>
public sealed class TenantMembershipService : ITenantMembershipService
{
    private static readonly string[] TenantClaimTypes = ["tenant_id", "tenantId", "tenant", "tenants"];
    
    private readonly AppDbContext _dbContext;

    public TenantMembershipService(AppDbContext dbContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
    }

    public HashSet<string> GetAuthorizedTenantsFromClaims(ClaimsPrincipal? user)
    {
        var tenants = new HashSet<string>(StringComparer.Ordinal);
        if (user is null)
            return tenants;

        foreach (var claim in user.Claims)
        {
            if (!TenantClaimTypes.Contains(claim.Type, StringComparer.Ordinal))
                continue;

            AddParsedTenants(claim.Value, tenants);
        }

        return tenants;
    }

    public async Task<bool> IsUserMemberOfTenantAsync(Guid tenantId, string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return false;

        // Parse the user ID string to Guid for clean parameterization by Npgsql
        if (!Guid.TryParse(userId, out var userGuid))
            return false;

        // Query the TenantMembership table for an active membership record
        return await _dbContext.TenantMemberships
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(
                m => m.UserId == userGuid && m.TenantId == tenantId && m.IsActive,
                cancellationToken);
    }

    public async Task<string?> GetActiveMembershipRoleAsync(
        Guid tenantId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await _dbContext.TenantMemberships
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(membership =>
                membership.TenantId == tenantId &&
                membership.UserId == userId &&
                membership.IsActive)
            .Select(membership => membership.Role)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public bool IsUserMemberOfTenantByClaimsOnly(ClaimsPrincipal? user, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            return false;

        var authorizedTenants = GetAuthorizedTenantsFromClaims(user);
        return authorizedTenants.Contains(tenantId);
    }

    /// <summary>
    /// Parses a claim value and adds the extracted tenant IDs to the target set.
    /// Handles JSON arrays, comma/space-delimited values, and single values.
    /// </summary>
    private static void AddParsedTenants(string? rawValue, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return;

        var trimmed = rawValue.Trim();

        // Try JSON array format: ["t-1","t-2"]
        if (trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            try
            {
                var array = JsonSerializer.Deserialize<string[]>(trimmed);
                if (array is not null)
                {
                    foreach (var item in array)
                    {
                        if (!string.IsNullOrWhiteSpace(item))
                            target.Add(item.Trim());
                    }
                }
                return;
            }
            catch (JsonException)
            {
                // Fall through to delimited parsing if not valid JSON
            }
        }

        // Parse comma- or space-separated values, or a single tenant ID
        foreach (var part in trimmed.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            target.Add(part);
        }
    }
}
