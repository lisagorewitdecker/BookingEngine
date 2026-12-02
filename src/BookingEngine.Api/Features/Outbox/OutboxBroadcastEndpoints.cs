using BookingEngine.Api.Common.Authentication;
using BookingEngine.Api.Contracts;
using BookingEngine.Api.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace BookingEngine.Api.Features.Outbox;

public static class OutboxBroadcastEndpoints
{
    private const string ApiKeyConfigurationPath = "InternalBroadcast:ApiKey";
    private const string ApiKeyHeaderName = "X-Internal-Outbox-Key";

    public static IEndpointRouteBuilder MapOutboxBroadcastEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/internal/outbox/broadcast", HandleBroadcastAsync)
            .WithName("BroadcastOutboxMessage")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest)
            .DisableAntiforgery();

        return app;
    }

    private static async Task<IResult> HandleBroadcastAsync(
        OutboxBroadcastRequest request,
        HttpContext httpContext,
        IConfiguration configuration,
        IHubContext<BookingsHub> hubContext,
        ILogger<IEndpointRouteBuilder> logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var configuredApiKey = configuration[ApiKeyConfigurationPath];
            var suppliedApiKey = httpContext.Request.Headers[ApiKeyHeaderName].ToString();
            if (!SharedSecret.Matches(configuredApiKey, suppliedApiKey))
            {
                return TypedResults.Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(request.EventType))
            {
                logger.LogWarning("Received broadcast request with empty EventType");
                return TypedResults.BadRequest();
            }

            if (!Guid.TryParse(request.TenantId, out var tenantId))
            {
                logger.LogWarning("Received broadcast request with invalid TenantId: {TenantId}", request.TenantId);
                return TypedResults.BadRequest();
            }

            // Send to tenant-specific group to enforce multi-tenant isolation
            var targetClients = hubContext.Clients.Group(BookingsHub.GetTenantGroupName(tenantId));

            var payload = new
            {
                request.OutboxMessageId,
                request.EventType,
                request.OccurredAtUtc,
                request.TenantId,
                request.Payload
            };

            logger.LogInformation(
                "Broadcasting {EventType} message {MessageId} to tenant {TenantId}",
                request.EventType,
                request.OutboxMessageId,
                request.TenantId);

            await targetClients.SendAsync(
                BookingsHub.ClientEventName,
                payload,
                cancellationToken);

            return TypedResults.Accepted("/internal/outbox/broadcast");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to broadcast outbox message {MessageId}", request.OutboxMessageId);
            throw;
        }
    }
}
