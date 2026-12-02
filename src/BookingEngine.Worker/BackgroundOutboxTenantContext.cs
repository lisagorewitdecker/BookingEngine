using BookingEngine.Api.Common.Tenancy;

namespace BookingEngine.Worker;

/// <summary>
/// A worker-safe ITenantContext implementation for background services
/// that process system-level records (e.g., outbox messages) across all tenants.
/// Returns null for TenantId to bypass tenant query filters on the DbContext.
/// </summary>
public sealed class BackgroundOutboxTenantContext : ITenantContext
{
    public Guid? TenantId => null;

    public string? IanaTimezone => null;

    public void SetTenant(Guid tenantId, string ianaTimezone)
    {
        // No-op: background workers do not operate within a tenant scope
    }
}
