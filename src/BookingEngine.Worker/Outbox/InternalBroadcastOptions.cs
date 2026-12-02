namespace BookingEngine.Worker.Outbox;

public sealed class InternalBroadcastOptions
{
    public const string SectionName = "InternalBroadcast";

    public string ApiKey { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }
}