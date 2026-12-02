using BookingEngine.Api.Common.Domain;

namespace BookingEngine.Api.Features.Availability.GetAvailableSlots;

public sealed class SlotCalculator
{
    public IReadOnlyList<TimeSlotDto> Calculate(
        DateOnly date,
        int slotMinutes,
        IEnumerable<AvailabilitySchedule> schedules,
        IEnumerable<Booking> existingBookings,
        DateTimeOffset? earliestStart = null,
        DateTimeOffset? latestStart = null,
        int bufferMinutesAfter = 0,
        TimeZoneInfo? timeZone = null)
    {
        if (slotMinutes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slotMinutes), "Slot duration must be greater than zero.");
        }
        if (bufferMinutesAfter < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferMinutesAfter), "Buffer minutes cannot be negative.");
        }

        var slotDuration = TimeSpan.FromMinutes(slotMinutes);
        var bufferDuration = TimeSpan.FromMinutes(bufferMinutesAfter);
        var dayOfWeek = date.DayOfWeek;

        // 1. Build availability windows for the requested date in the tenant's timezone
        var windows = schedules
            .Where(s => s.DayOfWeek == dayOfWeek && s.EndLocalTime > s.StartLocalTime)
            .Select(s => (
                Start: ToUtc(date, s.StartLocalTime, timeZone),
                End: ToUtc(date, s.EndLocalTime, timeZone)))
            .OrderBy(w => w.Start)
            .ToList();

        if (windows.Count == 0)
        {
            return [];
        }

        // 2. Collect busy intervals (exclude cancelled bookings if your Booking entity has Status)
        var busyIntervals = existingBookings
            .Where(b => b.EndUtc > b.StartUtc)
            .Select(b => (Start: (DateTimeOffset)b.StartUtc, End: (DateTimeOffset)b.EndUtc))
            .OrderBy(i => i.Start)
            .ToList();

        // 3. Subtract busy intervals from each availability window, then slice into slots
        var slots = new List<TimeSlotDto>();

        foreach (var window in windows)
        {
            var freeSpans = SubtractIntervals([(window.Start, window.End)], busyIntervals);

            foreach (var span in freeSpans)
            {
                var cursor = span.Start;
                while (cursor + slotDuration <= span.End)
                {
                    var slotEnd = cursor + slotDuration;
                    if (slotEnd + bufferDuration <= span.End
                        && (!earliestStart.HasValue || cursor >= earliestStart.Value)
                        && (!latestStart.HasValue || cursor <= latestStart.Value))
                    {
                        slots.Add(new TimeSlotDto(cursor, slotEnd));
                    }
                    cursor = slotEnd;
                }
            }
        }

        return slots;
    }

    private static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo? timeZone)
    {
        var localDateTime = DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified);
        if (timeZone is null)
        {
            return new DateTimeOffset(localDateTime, TimeSpan.Zero);
        }

        var offset = timeZone.GetUtcOffset(localDateTime);
        if (timeZone.IsAmbiguousTime(localDateTime))
        {
            offset = timeZone.GetAmbiguousTimeOffsets(localDateTime)
                .Where(candidate => !timeZone.IsDaylightSavingTime(new DateTimeOffset(localDateTime, candidate)))
                .DefaultIfEmpty(timeZone.GetAmbiguousTimeOffsets(localDateTime).Min())
                .First();
        }

        return new DateTimeOffset(localDateTime, offset).ToUniversalTime();
    }

    private static List<(DateTimeOffset Start, DateTimeOffset End)> SubtractIntervals(
        List<(DateTimeOffset Start, DateTimeOffset End)> freeSpans,
        List<(DateTimeOffset Start, DateTimeOffset End)> busyIntervals)
    {
        var current = freeSpans;

        foreach (var busy in busyIntervals)
        {
            var next = new List<(DateTimeOffset Start, DateTimeOffset End)>(current.Count);

            foreach (var span in current)
            {
                // No overlap
                if (busy.End <= span.Start || busy.Start >= span.End)
                {
                    next.Add(span);
                    continue;
                }

                // Left remainder before busy block
                if (busy.Start > span.Start)
                {
                    next.Add((span.Start, busy.Start));
                }

                // Right remainder after busy block
                if (busy.End < span.End)
                {
                    next.Add((busy.End, span.End));
                }
            }

            current = next;
            if (current.Count == 0)
            {
                break;
            }
        }

        return current;
    }
}