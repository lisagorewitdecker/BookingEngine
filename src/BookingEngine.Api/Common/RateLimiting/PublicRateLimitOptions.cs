using System.ComponentModel.DataAnnotations;

namespace BookingEngine.Api.Common.RateLimiting;

public sealed class PublicRateLimitOptions
{
    public const string SectionName = "RateLimiting";

    public bool Enabled { get; set; } = true;

    [Range(1, int.MaxValue)]
    public int SlotLookupPermitLimit { get; set; } = 120;

    [Range(1, int.MaxValue)]
    public int BookingCreatePermitLimit { get; set; } = 10;

    [Range(1, int.MaxValue)]
    public int WindowSeconds { get; set; } = 60;
}