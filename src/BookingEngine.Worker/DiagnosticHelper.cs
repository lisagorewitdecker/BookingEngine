using BookingEngine.Worker.Outbox;

namespace BookingEngine.Worker;

public static class DiagnosticHelper
{
    public static void LogConfigurationAtStartup(IConfiguration configuration)
    {
        var configuredBaseUrl = configuration[$"{InternalBroadcastOptions.SectionName}:BaseUrl"];
        var baseUrl = string.IsNullOrWhiteSpace(configuredBaseUrl)
            ? OutboxBroadcastClientServiceCollectionExtensions.DefaultApiBaseUrl
            : configuredBaseUrl;

        Console.WriteLine($"[DIAGNOSTIC] InternalBroadcast:BaseUrl = {baseUrl}");
        Console.Out.Flush();
    }
}
