using BookingEngine.Api.Contracts;

namespace BookingEngine.Worker.Outbox;

public interface IOutboxBroadcaster
{
    Task BroadcastAsync(OutboxBroadcastRequest request, CancellationToken cancellationToken);
}
