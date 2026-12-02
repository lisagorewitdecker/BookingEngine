namespace BookingEngine.Api.Features.Availability.GetAvailableSlots;

public sealed record GetAvailableSlotsQuery(
    Guid ResourceId,
    DateOnly Date,
    int SlotMinutes = 30);

public sealed record TimeSlotDto(
    DateTimeOffset StartTime,
    DateTimeOffset EndTime);

public sealed record GetAvailableSlotsResponse(
    Guid ResourceId,
    DateOnly Date,
    int SlotMinutes,
    IReadOnlyList<TimeSlotDto> Slots,
    string TimeZone = "UTC");