using System.Security.Claims;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Dashboard;

public sealed class CancelBookingValidator : AbstractValidator<CancelBookingRequest>
{
    public CancelBookingValidator()
    {
        RuleFor(request => request.Reason)
            .NotEmpty()
            .MaximumLength(500);
    }
}

public static class DashboardBookingEndpoints
{
    public static async Task<IResult> CancelBookingAsync(
        Guid bookingId,
        CancelBookingRequest request,
        ClaimsPrincipal user,
        IValidator<CancelBookingRequest> validator,
        AppDbContext dbContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        if (!DashboardUser.TryGetUserId(user, out var cancelledByUserId))
        {
            return Results.Forbid();
        }

        var booking = await dbContext.Bookings
            .SingleOrDefaultAsync(candidate => candidate.Id == bookingId, cancellationToken);
        if (booking is null)
        {
            return Results.NotFound();
        }

        var cancelledAtUtc = TruncateToPostgresTimestampPrecision(timeProvider.GetUtcNow().UtcDateTime);
        if (booking.Cancel(request.Reason, cancelledByUserId, cancelledAtUtc))
        {
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                var entry = dbContext.Entry(booking);
                await entry.ReloadAsync(cancellationToken);
                if (entry.State == EntityState.Detached || booking.Status != BookingStatus.Cancelled)
                {
                    throw;
                }
            }
        }

        return Results.Ok(new DashboardCancelResponse(
            booking.Id,
            booking.Status.ToString(),
            booking.CancellationReason,
            booking.CancelledAtUtc,
            booking.CancelledByUserId));
    }

    private static DateTime TruncateToPostgresTimestampPrecision(DateTime timestamp)
    {
        const long ticksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1_000;
        var ticks = timestamp.Ticks - timestamp.Ticks % ticksPerMicrosecond;
        return new DateTime(ticks, DateTimeKind.Utc);
    }
}