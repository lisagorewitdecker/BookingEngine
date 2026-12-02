using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Bookings.CreateBooking;

public sealed record CreateBookingResult(CreateBookingResponse Booking, bool IsReplay);

public sealed class CreateBookingHandler(
    AppDbContext dbContext,
    ITenantContext tenantContext,
    IValidator<CreateBookingCommand> validator,
    TimeProvider timeProvider)
{
    public async Task<CreateBookingResult> HandleAsync(
        CreateBookingCommand command,
        CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(command, cancellationToken);

        var tenantId = tenantContext.TenantId
            ?? throw new InvalidOperationException("Tenant context must be resolved before handling bookings.");

        var normalizedKey = command.IdempotencyKey.Trim();
        var normalizedEmail = command.CustomerEmail.Trim().ToLowerInvariant();

        // 1. Idempotency Check (scoped automatically to current tenant via Global Query Filter)
        var existingBooking = await FindByIdempotencyKeyAsync(normalizedKey, cancellationToken);

        if (existingBooking is not null)
        {
            // Ensure the retry payload matches the original request
            EnsureSamePayload(command, existingBooking, normalizedEmail);

            return new CreateBookingResult(CreateBookingResponse.FromEntity(existingBooking), IsReplay: true);
        }

        // 2. Load Resource (tenant-scoped via Global Query Filter)
        var resource = await dbContext.Resources
            .FirstOrDefaultAsync(r => r.Id == command.ResourceId, cancellationToken)
            ?? throw new DomainException("booking.resource_not_found", $"Resource '{command.ResourceId}' was not found.");

        // 3. Evaluate Tenant-Local Working Hours (DST-safe via IANA timezone)
        await EnsureWithinResourceScheduleAsync(
            resource,
            command.StartUtc,
            command.EndUtc,
            tenantContext.IanaTimezone!,
            cancellationToken);

        // 4. Create Aggregate (enforces lead time, horizon, buffer, and raises BookingCreatedEvent)
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;

        var booking = Booking.Create(
            tenantId: tenantId,
            resource: resource,
            customerEmail: normalizedEmail,
            idempotencyKey: normalizedKey,
            requestedStartUtc: command.StartUtc,
            requestedEndUtc: command.EndUtc,
            utcNow: utcNow);

        // 5. Serialize bookings per resource so the overlap check also sees bookings committed by concurrent
        //    requests. Without it, concurrent overlapping inserts wait on each other's exclusion-constraint
        //    check and PostgreSQL aborts all but one as deadlocks (40P01) after a one-second timeout.
        Booking? replayedBooking = null;
        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteInTransactionAsync(
            async ct =>
            {
                replayedBooking = null;

                var resourceLockKey = resource.Id.ToString();
                await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({resourceLockKey}, 0))",
                    ct);

                // 6. Repeat the idempotency check now that requests for this resource are serialized. It finds a
                //    booking committed while this request waited for the lock: by a concurrent request with the
                //    same key (replay it), or by an earlier attempt of this request whose commit could not be
                //    confirmed (nothing left to save).
                var committedBooking = await FindByIdempotencyKeyAsync(normalizedKey, ct);
                if (committedBooking is not null)
                {
                    if (committedBooking.Id != booking.Id)
                    {
                        EnsureSamePayload(command, committedBooking, normalizedEmail);
                        replayedBooking = committedBooking;
                    }

                    return;
                }

                // 7. Reject windows that overlap an active booking (stored EndUtc already includes the cleanup buffer)
                var overlapsExistingBooking = await dbContext.Bookings
                    .AsNoTracking()
                    .AnyAsync(b =>
                        b.ResourceId == resource.Id &&
                        b.Status != BookingStatus.Cancelled &&
                        b.StartUtc < booking.EndUtc &&
                        b.EndUtc > booking.StartUtc,
                        ct);

                if (overlapsExistingBooking)
                {
                    throw new DomainException(
                        "booking.slot_conflict",
                        "The requested time overlaps an existing booking or its cleanup time. Please choose another slot.");
                }

                if (dbContext.Entry(booking).State == EntityState.Detached)
                {
                    dbContext.Bookings.Add(booking);
                }

                // Save without accepting changes so a retry can safely reuse the tracked booking and outbox row.
                await dbContext.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            },
            async ct => await dbContext.Bookings
                .AsNoTracking()
                .AnyAsync(candidate => candidate.Id == booking.Id, ct),
            cancellationToken);

        if (replayedBooking is not null)
        {
            // This request saved nothing; drop the booking and outbox row it prepared.
            dbContext.ChangeTracker.Clear();
            return new CreateBookingResult(CreateBookingResponse.FromEntity(replayedBooking), IsReplay: true);
        }

        // Commits Booking + OutboxMessage in one atomic transaction. The exclusion constraint (23P01, mapped by
        // GlobalExceptionHandler) remains the backstop for writes that do not go through this handler.
        dbContext.ChangeTracker.AcceptAllChanges();

        return new CreateBookingResult(CreateBookingResponse.FromEntity(booking), IsReplay: false);
    }

    private Task<Booking?> FindByIdempotencyKeyAsync(string normalizedKey, CancellationToken cancellationToken) =>
        dbContext.Bookings
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.IdempotencyKey == normalizedKey, cancellationToken);

    private static void EnsureSamePayload(CreateBookingCommand command, Booking existingBooking, string normalizedEmail)
    {
        var isSamePayload =
            existingBooking.ResourceId == command.ResourceId &&
            existingBooking.CustomerEmail == normalizedEmail &&
            existingBooking.StartUtc == command.StartUtc;

        if (!isSamePayload)
        {
            throw new DomainException(
                "booking.idempotency_payload_mismatch",
                "This Idempotency-Key was already used with different booking parameters.");
        }
    }

    private async Task EnsureWithinResourceScheduleAsync(
        Resource resource,
        DateTime startUtc,
        DateTime endUtc,
        string ianaTimezone,
        CancellationToken cancellationToken)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById(ianaTimezone);
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(startUtc, tz);
        var localEnd = TimeZoneInfo.ConvertTimeFromUtc(endUtc.AddMinutes(resource.BufferMinutesAfter), tz);

        // Prevent bookings spanning across midnight into a different local day
        if (localStart.Date != localEnd.Date)
        {
            throw new DomainException(
                "booking.multi_day_not_supported",
                "Bookings (including cleanup buffer) must start and end on the same local calendar day.");
        }

        var dayOfWeek = localStart.DayOfWeek;
        var requestedStartTime = TimeOnly.FromDateTime(localStart);
        var requestedEndTime = TimeOnly.FromDateTime(localEnd);

        var fitsSchedule = await dbContext.AvailabilitySchedules
            .AsNoTracking()
            .AnyAsync(s =>
                s.ResourceId == resource.Id &&
                s.DayOfWeek == dayOfWeek &&
                s.StartLocalTime <= requestedStartTime &&
                s.EndLocalTime >= requestedEndTime,
                cancellationToken);

        if (!fitsSchedule)
        {
            throw new DomainException(
                "booking.outside_operating_hours",
                $"The requested window falls outside the resource's {dayOfWeek} availability schedule ({ianaTimezone}).");
        }
    }
}