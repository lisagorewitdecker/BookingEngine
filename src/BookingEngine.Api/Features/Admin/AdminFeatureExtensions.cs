using BookingEngine.Api.Features.Admin.Availability;
using BookingEngine.Api.Features.Admin.Members;
using BookingEngine.Api.Features.Admin.Resources;
using BookingEngine.Api.Features.Admin.Tenants;
using BookingEngine.Api.Features.Admin.Tokens;

namespace BookingEngine.Api.Features.Admin;

public static class AdminFeatureExtensions
{
    public static IServiceCollection AddAdminFeatures(this IServiceCollection services)
    {
        services.AddScoped<RequireAdminKeyEndpointFilter>();
        services.AddScoped<ResolveRouteTenantEndpointFilter>();
        services.AddSingleton<TenantTokenIssuer>();
        return services;
    }

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var adminGroup = app.MapGroup("/admin")
            .WithTags("Admin")
            .AddEndpointFilter<RequireAdminKeyEndpointFilter>();

        adminGroup.MapCreateTenantEndpoint();
        adminGroup.MapListTenantsEndpoint();

        var tenantGroup = adminGroup.MapGroup("/tenants/{tenantId:guid}")
            .AddEndpointFilter<ResolveRouteTenantEndpointFilter>();

        tenantGroup.MapCreateResourceEndpoint();
        tenantGroup.MapReplaceAvailabilityEndpoint();
        tenantGroup.MapUpsertMemberEndpoint();
        tenantGroup.MapIssueTokenEndpoint();

        return app;
    }
}