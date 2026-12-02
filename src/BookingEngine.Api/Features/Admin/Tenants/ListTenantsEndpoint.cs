using BookingEngine.Api.Common.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Admin.Tenants;

public sealed record TenantSummaryResponse(
    Guid TenantId,
    string Name,
    string Slug,
    string IanaTimezone,
    DateTime CreatedAtUtc);

public static class ListTenantsEndpoint
{
    public static RouteGroupBuilder MapListTenantsEndpoint(this RouteGroupBuilder group)
    {
        group.MapGet("/tenants", HandleAsync)
            .WithName("ListTenants")
            .Produces<IReadOnlyList<TenantSummaryResponse>>();

        return group;
    }

    private static async Task<IReadOnlyList<TenantSummaryResponse>> HandleAsync(
        AppDbContext dbContext,
        CancellationToken cancellationToken) =>
        await dbContext.Tenants
            .AsNoTracking()
            .OrderBy(tenant => tenant.Slug)
            .Select(tenant => new TenantSummaryResponse(
                tenant.Id,
                tenant.Name,
                tenant.Slug,
                tenant.IanaTimezone,
                tenant.CreatedAtUtc))
            .ToListAsync(cancellationToken);
}