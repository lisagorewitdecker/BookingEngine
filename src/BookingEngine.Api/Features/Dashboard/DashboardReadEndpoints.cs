using System.Globalization;
using System.Security.Claims;
using System.Text;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Api.Features.Admin.Availability;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Dashboard;

public static class DashboardReadEndpoints
{
    public static async Task<IResult> GetSessionAsync(
        ClaimsPrincipal user,
        ITenantContext tenantContext,
        ITenantMembershipService membershipService,
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is not { } tenantId || !DashboardUser.TryGetUserId(user, out var userId))
        {
            return Results.Forbid();
        }

        var tenant = await dbContext.Tenants.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == tenantId, cancellationToken);
        if (tenant is null)
        {
            return Results.NotFound();
        }

        var role = await membershipService.GetActiveMembershipRoleAsync(tenantId, userId, cancellationToken);
        if (role is null)
        {
            return Results.Forbid();
        }

        return Results.Ok(new DashboardSessionResponse(
            tenant.Id,
            tenant.Name,
            tenant.Slug,
            tenant.IanaTimezone,
            userId,
            role));
    }

    public static async Task<IResult> ListBookingsAsync(
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        string? status,
        Guid? resourceId,
        int? limit,
        string? cursor,
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var pageSize = limit ?? 100;
        if (pageSize is < 1 or > 200 ||
            (fromUtc is { } from && toUtc is { } to && from > to))
        {
            return Results.BadRequest();
        }

        DateTime? cursorStartUtc = null;
        Guid? cursorBookingId = null;
        if (cursor is not null)
        {
            if (!TryDecodeCursor(cursor, out var decodedStartUtc, out var decodedBookingId))
            {
                return Results.BadRequest();
            }

            cursorStartUtc = decodedStartUtc;
            cursorBookingId = decodedBookingId;
        }

        BookingStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<BookingStatus>(status, ignoreCase: true, out var value) || !Enum.IsDefined(value))
            {
                return Results.BadRequest();
            }

            parsedStatus = value;
        }

        var query = from booking in dbContext.Bookings.AsNoTracking()
                    join resource in dbContext.Resources.AsNoTracking()
                        on booking.ResourceId equals resource.Id
                    select new { Booking = booking, ResourceName = resource.Name };

        if (fromUtc.HasValue)
        {
            var fromValue = fromUtc.Value.UtcDateTime;
            query = query.Where(item => item.Booking.StartUtc >= fromValue);
        }

        if (toUtc.HasValue)
        {
            var toValue = toUtc.Value.UtcDateTime;
            query = query.Where(item => item.Booking.StartUtc <= toValue);
        }

        if (parsedStatus is { } bookingStatus)
        {
            query = query.Where(item => item.Booking.Status == bookingStatus);
        }

        if (resourceId is { } requestedResourceId)
        {
            query = query.Where(item => item.Booking.ResourceId == requestedResourceId);
        }

        if (cursorStartUtc is { } startUtc && cursorBookingId is { } bookingId)
        {
            query = query.Where(item => EF.Functions.GreaterThan(
                ValueTuple.Create(item.Booking.StartUtc, item.Booking.Id),
                ValueTuple.Create(startUtc, bookingId)));
        }

        var rows = await query
            .OrderBy(item => item.Booking.StartUtc)
            .ThenBy(item => item.Booking.Id)
            .Take(pageSize + 1)
            .Select(item => new DashboardBookingResponse(
                item.Booking.Id,
                item.Booking.ResourceId,
                item.ResourceName,
                item.Booking.CustomerEmail,
                item.Booking.StartUtc,
                item.Booking.EndUtc,
                item.Booking.Status.ToString(),
                item.Booking.CancellationReason,
                item.Booking.CancelledAtUtc,
                item.Booking.CancelledByUserId,
                item.Booking.CreatedAtUtc))
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = EncodeCursor(last.StartUtc, last.BookingId);
        }

        return Results.Ok(new DashboardBookingListResponse(rows, nextCursor is not null, nextCursor));
    }

    public static async Task<IResult> ListResourcesAsync(
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var resources = await dbContext.Resources.AsNoTracking()
            .OrderBy(resource => resource.Name)
            .Select(resource => new
            {
                resource.Id,
                resource.Name,
                resource.ResourceType,
                resource.Capacity,
                resource.BufferMinutesAfter,
                resource.IsActive
            })
            .ToListAsync(cancellationToken);

        var schedules = await dbContext.AvailabilitySchedules.AsNoTracking()
            .OrderBy(schedule => schedule.DayOfWeek)
            .ThenBy(schedule => schedule.StartLocalTime)
            .Select(schedule => new
            {
                schedule.ResourceId,
                Window = new AvailabilityWindowRequest(
                    schedule.DayOfWeek,
                    schedule.StartLocalTime,
                    schedule.EndLocalTime)
            })
            .ToListAsync(cancellationToken);
        var windowsByResource = schedules.GroupBy(schedule => schedule.ResourceId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<AvailabilityWindowRequest>)group.Select(x => x.Window).ToArray());

        return Results.Ok(resources.Select(resource => new DashboardResourceResponse(
            resource.Id,
            resource.Name,
            resource.ResourceType.ToString(),
            resource.Capacity,
            resource.BufferMinutesAfter,
            resource.IsActive,
            windowsByResource.GetValueOrDefault(resource.Id, []))).ToArray());
    }

    private static string EncodeCursor(DateTime startUtc, Guid bookingId)
    {
        var value = string.Concat(
            startUtc.Ticks.ToString(CultureInfo.InvariantCulture),
            ":",
            bookingId.ToString("N"));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static bool TryDecodeCursor(string cursor, out DateTime startUtc, out Guid bookingId)
    {
        startUtc = default;
        bookingId = default;
        if (cursor.Length == 0 || cursor.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            return false;
        }

        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            base64 += new string('=', (4 - base64.Length % 4) % 4);
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            var separator = decoded.IndexOf(':');
            if (separator <= 0 || separator == decoded.Length - 1 ||
                !long.TryParse(decoded.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
                ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks ||
                !Guid.TryParseExact(decoded.AsSpan(separator + 1), "N", out bookingId))
            {
                return false;
            }

            startUtc = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}