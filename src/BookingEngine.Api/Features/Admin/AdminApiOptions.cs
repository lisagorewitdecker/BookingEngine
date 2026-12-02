using System.Text;

namespace BookingEngine.Api.Features.Admin;

public sealed class AdminApiOptions
{
    public const string SectionName = "Admin";

    public string? ApiKey { get; set; }

    public static bool HasValidApiKeyLength(string? apiKey) =>
        apiKey is null || (!string.IsNullOrWhiteSpace(apiKey) && Encoding.UTF8.GetByteCount(apiKey) >= 32);
}