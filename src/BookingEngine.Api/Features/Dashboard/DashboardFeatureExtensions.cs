using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Features.Admin.Availability;
using BookingEngine.Api.Features.Admin.Resources;

namespace BookingEngine.Api.Features.Dashboard;

public static class DashboardFeatureExtensions
{
    public static RouteGroupBuilder MapDashboardEndpoints(this RouteGroupBuilder apiGroup)
    {
        var dashboardGroup = apiGroup.MapGroup("/dashboard")
            .WithTags("Dashboard")
            .RequireAuthorization(AuthorizationPolicies.TenantMember);

        dashboardGroup.MapGet("/session", DashboardReadEndpoints.GetSessionAsync)
            .Produces<DashboardSessionResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        dashboardGroup.MapGet("/bookings", DashboardReadEndpoints.ListBookingsAsync)
            .Produces<DashboardBookingListResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithDescription("Accepts an optional base64url cursor for keyset pagination. The cursor is returned as nextCursor; an unreadable cursor returns 400.");
        dashboardGroup.MapPost("/bookings/{bookingId:guid}/cancel", DashboardBookingEndpoints.CancelBookingAsync)
            .RequireAuthorization(AuthorizationPolicies.TenantAdmin)
            .Produces<DashboardCancelResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        dashboardGroup.MapGet("/resources", DashboardReadEndpoints.ListResourcesAsync)
            .Produces<IReadOnlyList<DashboardResourceResponse>>();
        dashboardGroup.MapPost("/resources", DashboardResourceEndpoints.CreateResourceAsync)
            .RequireAuthorization(AuthorizationPolicies.TenantAdmin)
            .Produces<CreateResourceResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest);
        dashboardGroup.MapPut("/resources/{resourceId:guid}", DashboardResourceEndpoints.UpdateResourceAsync)
            .RequireAuthorization(AuthorizationPolicies.TenantAdmin)
            .Produces<DashboardResourceResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        dashboardGroup.MapPut("/resources/{resourceId:guid}/availability", DashboardResourceEndpoints.ReplaceAvailabilityAsync)
            .RequireAuthorization(AuthorizationPolicies.TenantAdmin)
            .Produces<ReplaceAvailabilityResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return apiGroup;
    }
}