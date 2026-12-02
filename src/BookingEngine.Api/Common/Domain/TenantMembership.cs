namespace BookingEngine.Api.Common.Domain;

/// <summary>
/// Represents membership of a user in a tenant.
/// Used for fast, authoritative checks of tenant membership in BookingsHub and other services.
/// Composite unique index on (UserId, TenantId) prevents duplicates and enables efficient lookups.
/// </summary>
public sealed class TenantMembership
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid TenantId { get; set; }
    public string Role { get; set; } = "Member";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
