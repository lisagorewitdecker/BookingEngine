using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.RateLimiting;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Availability.GetAvailableSlots;

public static class GetAvailableSlotsEndpoint
{
    public static IEndpointRouteBuilder MapGetAvailableSlotsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet("availability/slots", HandleAsync)
            .WithName("GetAvailableSlots")
            .WithTags("Availability")
            .RequireRateLimiting(RateLimitingExtensions.SlotLookupPolicy)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        return app;
    }

    private static async Task<Results<Ok<GetAvailableSlotsResponse>, BadRequest>> HandleAsync(
        Guid resourceId,
        DateOnly date,
        int? slotMinutes,
        int? utcOffsetMinutes,
        AppDbContext dbContext,
        SlotCalculator calculator,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (resourceId == Guid.Empty)
        {
            return TypedResults.BadRequest();
        }

        var effectiveSlotMinutes = slotMinutes is > 0 ? slotMinutes.Value : 30;

        var offset = TimeSpan.FromMinutes(utcOffsetMinutes ?? 0);
        if (offset < TimeSpan.FromHours(-14) || offset > TimeSpan.FromHours(14))
        {
            return TypedResults.BadRequest();
        }

        // Pad the query window by ±1 day so bookings near timezone/UTC day boundaries are captured
        var dayStartWithPadding = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), offset)
            .AddDays(-1)
            .ToUniversalTime();
        var dayEndWithPadding = new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), offset)
            .AddDays(1)
            .ToUniversalTime();

        var resource = await dbContext.Resources
            .AsNoTracking()
            .Where(candidate => candidate.Id == resourceId)
            .Select(candidate => new { candidate.IsActive, candidate.BufferMinutesAfter })
            .FirstOrDefaultAsync(cancellationToken);

        var tenantIanaTimezone = string.IsNullOrWhiteSpace(tenantContext.IanaTimezone)
            ? TimeZoneInfo.Utc.Id
            : tenantContext.IanaTimezone;
        var tenantTimeZone = TimeZoneInfo.FindSystemTimeZoneById(tenantIanaTimezone);

        if (resource is { IsActive: false })
        {
            return TypedResults.Ok(new GetAvailableSlotsResponse(
                resourceId,
                date,
                effectiveSlotMinutes,
                [],
                tenantIanaTimezone));
        }

        var dayOfWeek = date.DayOfWeek;

        var schedules = await dbContext.AvailabilitySchedules
            .AsNoTracking()
            .Where(s => s.ResourceId == resourceId && s.DayOfWeek == dayOfWeek)
            .ToListAsync(cancellationToken);

        var bookings = await dbContext.Bookings
            .AsNoTracking()
            .Where(b => b.ResourceId == resourceId
                        && b.StartUtc < dayEndWithPadding
                        && b.EndUtc > dayStartWithPadding
                        && b.Status != BookingStatus.Cancelled)
            .ToListAsync(cancellationToken);

        var now = timeProvider.GetUtcNow();
        var slots = calculator.Calculate(
            date,
            effectiveSlotMinutes,
            schedules,
            bookings,
            now.Add(Booking.MinimumLeadTime),
            now.Add(Booking.MaximumAdvanceHorizon),
            resource?.BufferMinutesAfter ?? 0,
            tenantTimeZone);

        return TypedResults.Ok(new GetAvailableSlotsResponse(
            resourceId,
            date,
            effectiveSlotMinutes,
            slots,
            tenantIanaTimezone));
    }
}