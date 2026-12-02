using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Admin;

public sealed class ResolveRouteTenantEndpointFilter(
    AppDbContext dbContext,
    ITenantContext tenantContext) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!Guid.TryParse(context.HttpContext.Request.RouteValues["tenantId"]?.ToString(), out var tenantId) ||
            tenantId == Guid.Empty)
        {
            return Results.NotFound();
        }

        var tenant = await dbContext.Tenants
            .AsNoTracking()
            .Where(candidate => candidate.Id == tenantId)
            .Select(candidate => new { candidate.Id, candidate.IanaTimezone })
            .SingleOrDefaultAsync(context.HttpContext.RequestAborted);

        if (tenant is null)
        {
            return Results.NotFound();
        }

        tenantContext.SetTenant(tenant.Id, tenant.IanaTimezone);
        return await next(context);
    }
}