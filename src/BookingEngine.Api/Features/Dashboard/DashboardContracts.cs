using System.Text.Json.Serialization;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Features.Admin.Availability;

namespace BookingEngine.Api.Features.Dashboard;

public sealed record DashboardSessionResponse(
    Guid TenantId,
    string TenantName,
    string TenantSlug,
    string IanaTimezone,
    Guid UserId,
    string Role);

public sealed record DashboardBookingListResponse(
    IReadOnlyList<DashboardBookingResponse> Bookings,
    bool Truncated,
    string? NextCursor);

public sealed record DashboardBookingResponse(
    Guid BookingId,
    Guid ResourceId,
    string ResourceName,
    string CustomerEmail,
    DateTime StartUtc,
    DateTime EndUtc,
    string Status,
    string? CancellationReason,
    DateTime? CancelledAtUtc,
    Guid? CancelledByUserId,
    DateTime CreatedAtUtc);

public sealed record DashboardCancelResponse(
    Guid BookingId,
    string Status,
    string? CancellationReason,
    DateTime? CancelledAtUtc,
    Guid? CancelledByUserId);

public sealed record CancelBookingRequest(string Reason);

public sealed record DashboardResourceResponse(
    Guid ResourceId,
    string Name,
    string ResourceType,
    int Capacity,
    int BufferMinutesAfter,
    bool IsActive,
    IReadOnlyList<AvailabilityWindowRequest> Availability);

public sealed record UpdateResourceRequest(
    string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ResourceType>))] ResourceType ResourceType,
    int Capacity,
    int BufferMinutesAfter,
    bool IsActive);