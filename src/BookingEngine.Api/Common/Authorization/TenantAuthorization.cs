using System.Security.Claims;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.AspNetCore.Authorization;

namespace BookingEngine.Api.Common.Authorization;

public static class AuthorizationPolicies
{
    public const string TenantMember = "TenantMember";
    public const string TenantAdmin = "TenantAdmin";
}

public sealed record TenantMembershipRequirement(string? RequiredRole = null) : IAuthorizationRequirement;

public sealed class TenantMembershipHandler(
    ITenantMembershipService membershipService,
    ITenantContext tenantContext) : AuthorizationHandler<TenantMembershipRequirement>
{
    private const string TenantRouteKey = "tenantId";
    private const string TenantQueryKey = "tenantId";

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        TenantMembershipRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            return;
        }

        var tenantId = ResolveTenantId(context);
        if (tenantId is null || tenantId == Guid.Empty || !HasTenantClaim(context.User, tenantId.Value))
        {
            return;
        }

        var rawUserId = context.User.FindFirst("sub")?.Value ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(rawUserId, out var userId) || userId == Guid.Empty)
        {
            return;
        }

        var cancellationToken = context.Resource is HttpContext httpContext
            ? httpContext.RequestAborted
            : CancellationToken.None;
        var role = await membershipService.GetActiveMembershipRoleAsync(tenantId.Value, userId, cancellationToken);
        if (role is null || (requirement.RequiredRole is not null &&
                             !string.Equals(role, requirement.RequiredRole, StringComparison.Ordinal)))
        {
            return;
        }

        context.Succeed(requirement);
    }

    // Authorization runs before TenantResolutionMiddleware, so the tenant named by the request is read here too.
    private Guid? ResolveTenantId(AuthorizationHandlerContext context)
    {
        if (context.Resource is Guid requestedTenantId)
        {
            return requestedTenantId;
        }

        var requestedTenantIds = new HashSet<Guid>();
        if (tenantContext.TenantId is { } contextTenantId)
        {
            requestedTenantIds.Add(contextTenantId);
        }

        if (context.Resource is HttpContext httpContext)
        {
            string?[] rawTenantIds =
            [
                httpContext.Request.RouteValues[TenantRouteKey]?.ToString(),
                httpContext.Request.Headers[TenantResolutionMiddleware.TenantHeaderName].ToString(),
                httpContext.Request.Query[TenantQueryKey].ToString()
            ];

            foreach (var rawTenantId in rawTenantIds)
            {
                if (string.IsNullOrWhiteSpace(rawTenantId))
                {
                    continue;
                }

                if (!Guid.TryParse(rawTenantId, out var parsedTenantId))
                {
                    return null;
                }

                requestedTenantIds.Add(parsedTenantId);
            }
        }

        return requestedTenantIds.Count switch
        {
            0 => GetSingleTenantId(context.User),
            1 => requestedTenantIds.Single(),
            _ => null
        };
    }

    private bool HasTenantClaim(ClaimsPrincipal user, Guid tenantId) =>
        membershipService.GetAuthorizedTenantsFromClaims(user)
            .Any(value => Guid.TryParse(value, out var claimedTenantId) && claimedTenantId == tenantId);

    private Guid? GetSingleTenantId(ClaimsPrincipal user)
    {
        var tenantIds = membershipService.GetAuthorizedTenantsFromClaims(user)
            .Select(value => Guid.TryParse(value, out var tenantId) ? tenantId : (Guid?)null)
            .Where(tenantId => tenantId.HasValue)
            .Select(tenantId => tenantId!.Value)
            .Distinct()
            .Take(2)
            .ToArray();

        return tenantIds.Length == 1 ? tenantIds[0] : null;
    }
}

public static class TenantAuthorizationExtensions
{
    public static IServiceCollection AddTenantAuthorization(this IServiceCollection services)
    {
        services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthorizationPolicies.TenantMember, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new TenantMembershipRequirement());
            });

            options.AddPolicy(AuthorizationPolicies.TenantAdmin, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new TenantMembershipRequirement(TenantRoles.Admin));
            });
        });
        services.AddScoped<IAuthorizationHandler, TenantMembershipHandler>();
        return services;
    }
}