using System.Security.Claims;

namespace BookingEngine.Api.Features.Dashboard;

internal static class DashboardUser
{
    public static bool TryGetUserId(ClaimsPrincipal user, out Guid userId)
    {
        var subject = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(subject, out userId) && userId != Guid.Empty;
    }
}