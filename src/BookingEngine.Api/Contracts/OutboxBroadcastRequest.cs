using System.Text.Json;

namespace BookingEngine.Api.Contracts;

public sealed record OutboxBroadcastRequest(
    Guid OutboxMessageId,
    string EventType,
    DateTimeOffset OccurredAtUtc,
    string? TenantId,
    JsonElement Payload);
