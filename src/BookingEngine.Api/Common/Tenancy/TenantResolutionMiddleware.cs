using BookingEngine.Api.Common.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Common.Tenancy;

public sealed class TenantResolutionMiddleware(RequestDelegate next)
{
    public const string TenantHeaderName = "X-Tenant-Id";

    public async Task InvokeAsync(
        HttpContext httpContext,
        ITenantContext tenantContext,
        AppDbContext dbContext)
    {
        var rawTenantId = ExtractTenantId(httpContext.Request);

        if (!string.IsNullOrWhiteSpace(rawTenantId))
        {
            if (!Guid.TryParse(rawTenantId, out var parsedTenantId) || parsedTenantId == Guid.Empty)
            {
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                await httpContext.Response.WriteAsJsonAsync(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Invalid Tenant Identifier",
                    Detail = $"Header '{TenantHeaderName}' must be a valid non-empty GUID.",
                    Instance = $"{httpContext.Request.Method} {httpContext.Request.Path}"
                }, cancellationToken: httpContext.RequestAborted);
                return;
            }

            // Tenants table has no global query filter, so this safely looks up tenant metadata
            var tenant = await dbContext.Tenants
                .AsNoTracking()
                .Where(t => t.Id == parsedTenantId)
                .Select(t => new { t.Id, t.IanaTimezone })
                .FirstOrDefaultAsync(httpContext.RequestAborted);

            if (tenant is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                await httpContext.Response.WriteAsJsonAsync(new ProblemDetails
                {
                    Status = StatusCodes.Status404NotFound,
                    Title = "Tenant Not Found",
                    Detail = $"No tenant exists with ID '{parsedTenantId}'.",
                    Instance = $"{httpContext.Request.Method} {httpContext.Request.Path}"
                }, cancellationToken: httpContext.RequestAborted);
                return;
            }

            tenantContext.SetTenant(tenant.Id, tenant.IanaTimezone);
        }

        await next(httpContext);
    }

    private static string? ExtractTenantId(HttpRequest request)
    {
        if (request.Headers.TryGetValue(TenantHeaderName, out var headerValues))
        {
            return headerValues.FirstOrDefault();
        }

        // Fallback for SignalR WebSocket connections where custom headers aren't supported by browsers
        if (request.Query.TryGetValue("tenantId", out var queryValues))
        {
            return queryValues.FirstOrDefault();
        }

        return null;
    }
}