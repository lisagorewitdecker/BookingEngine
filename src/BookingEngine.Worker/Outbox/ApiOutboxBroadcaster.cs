using BookingEngine.Api.Contracts;
using Microsoft.Extensions.Options;

namespace BookingEngine.Worker.Outbox;

public sealed class ApiOutboxBroadcaster(
    HttpClient httpClient,
    IOptions<InternalBroadcastOptions> options) : IOutboxBroadcaster
{
    public const string HeaderName = "X-Internal-Outbox-Key";

    public async Task BroadcastAsync(OutboxBroadcastRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/internal/outbox/broadcast")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add(HeaderName, options.Value.ApiKey);

        using var response = await httpClient.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
