using Microsoft.Extensions.Options;

namespace BookingEngine.Worker.Outbox;

public static class OutboxBroadcastClientServiceCollectionExtensions
{
    public const string DefaultApiBaseUrl = "https+http://api";

    public static IServiceCollection AddInternalOutboxBroadcastClient(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services
            .AddOptions<InternalBroadcastOptions>()
            .BindConfiguration(InternalBroadcastOptions.SectionName)
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ApiKey),
                $"{InternalBroadcastOptions.SectionName}:ApiKey must be configured.")
            .Validate(
                options => string.IsNullOrWhiteSpace(options.BaseUrl) ||
                           (Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri) &&
                            baseUri.Scheme is "http" or "https" or "https+http"),
                $"{InternalBroadcastOptions.SectionName}:BaseUrl must be an absolute HTTP, HTTPS, or https+http URI when configured.")
            .ValidateOnStart();

        services.AddHttpClient<IOutboxBroadcaster, ApiOutboxBroadcaster>((serviceProvider, client) =>
        {
            var baseUrl = serviceProvider
                .GetRequiredService<IOptions<InternalBroadcastOptions>>()
                .Value
                .BaseUrl;
            client.BaseAddress = new Uri(
                string.IsNullOrWhiteSpace(baseUrl) ? DefaultApiBaseUrl : baseUrl,
                UriKind.Absolute);
        });

        return services;
    }
}