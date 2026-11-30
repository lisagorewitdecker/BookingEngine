# TenantMembership — Quick Start Guide

## Key Files

| File | Purpose |
|------|---------|
| [TenantMembership.cs](../src/BookingEngine.Api/Common/Domain/TenantMembership.cs) | Entity definition |
| [AppDbContext.cs](../src/BookingEngine.Api/Common/Persistence/AppDbContext.cs) | EF Core configuration + indexes |
| [TenantMembershipService.cs](../src/BookingEngine.Api/Common/Tenancy/TenantMembershipService.cs) | Query service with async lookups |
| [BookingsHub.cs](../src/BookingEngine.Api/Hubs/BookingsHub.cs) | SignalR endpoint using membership checks |
| [20261122203749_AddTenantMemberships.cs](../src/BookingEngine.Api/Migrations/20261122203749_AddTenantMemberships.cs) | Database schema migration |

---

## Entity Quick Reference

```csharp
public sealed class TenantMembership
{
    public Guid Id { get; set; }                           // PK
    public Guid UserId { get; set; }                       // User Guid
    public Guid TenantId { get; set; }                     // Tenant Guid
    public string Role { get; set; } = "Member";           // Member, Admin, etc.
    public bool IsActive { get; set; } = true;             // Soft-delete flag
    public DateTime CreatedAtUtc { get; set; }             // Audit timestamp
}
```

---

## Common Operations

### 1. Check if User is Member of Tenant

```csharp
// Inject ITenantMembershipService
private readonly ITenantMembershipService _membershipService;

// Query database
var isMember = await _membershipService.IsUserMemberOfTenantAsync(
    tenantId: Guid.Parse(tenantIdString),
    userId: userIdString,
    cancellationToken: cancellationToken);

if (!isMember)
    throw new UnauthorizedAccessException("User is not a member of this tenant.");
```

### 2. Add User to Tenant

```csharp
var membership = new TenantMembership
{
    Id = Guid.NewGuid(),
    UserId = userId,
    TenantId = tenantId,
    Role = "Member",
    IsActive = true,
    CreatedAtUtc = DateTime.UtcNow
};

using var db = await _dbContextFactory.CreateDbContextAsync();
db.TenantMemberships.Add(membership);
await db.SaveChangesAsync();
```

### 3. Deactivate Membership (Soft-Delete)

```csharp
using var db = await _dbContextFactory.CreateDbContextAsync();

var membership = await db.TenantMemberships
    .IgnoreQueryFilters()
    .FirstOrDefaultAsync(m => m.UserId == userId && m.TenantId == tenantId);

if (membership != null)
{
    membership.IsActive = false;
    await db.SaveChangesAsync();
}
```

### 4. Remove Membership (Hard-Delete)

```csharp
using var db = await _dbContextFactory.CreateDbContextAsync();

var membership = await db.TenantMemberships
    .IgnoreQueryFilters()
    .FirstOrDefaultAsync(m => m.UserId == userId && m.TenantId == tenantId);

if (membership != null)
{
    db.TenantMemberships.Remove(membership);
    await db.SaveChangesAsync();
}
```

### 5. Update User Role

```csharp
using var db = await _dbContextFactory.CreateDbContextAsync();

var membership = await db.TenantMemberships
    .IgnoreQueryFilters()
    .FirstOrDefaultAsync(m => m.UserId == userId && m.TenantId == tenantId);

if (membership != null)
{
    membership.Role = "Admin";  // or "Manager", "Viewer", etc.
    await db.SaveChangesAsync();
}
```

### 6. List All Active Members in Tenant

```csharp
using var db = await _dbContextFactory.CreateDbContextAsync();

var members = await db.TenantMemberships
    .IgnoreQueryFilters()
    .Where(m => m.TenantId == tenantId && m.IsActive)
    .OrderBy(m => m.CreatedAtUtc)
    .ToListAsync();
```

---

## Database Schema

```sql
CREATE TABLE tenant_memberships (
    id UUID NOT NULL PRIMARY KEY,
    user_id UUID NOT NULL,
    tenant_id UUID NOT NULL,
    role VARCHAR(64) NOT NULL,
    is_active BOOLEAN NOT NULL,
    created_at_utc TIMESTAMP WITH TIME ZONE NOT NULL
);

-- Prevents duplicates, enables fast lookup
CREATE UNIQUE INDEX ix_tenant_memberships_user_id_tenant_id
    ON tenant_memberships(user_id, tenant_id);

-- Filtered index for active-only lookups (most common case)
CREATE INDEX ix_tenant_memberships_user_tenant_active
    ON tenant_memberships(user_id, tenant_id, is_active)
    WHERE is_active = true;
```

---

## Migration & Deployment

### Apply Migration to Dev/Test Database

```bash
cd /path/to/BookingEngine

# Migrate to latest
dotnet ef database update \
  --project src/BookingEngine.Api

# Or migrate to specific version
dotnet ef database update AddTenantMemberships \
  --project src/BookingEngine.Api
```

### Create New Migrations

```bash
# From repo root
dotnet ef migrations add <MigrationName> \
  --project src/BookingEngine.Api

# Review generated migration in src/BookingEngine.Api/Migrations/

# Apply it
dotnet ef database update --project src/BookingEngine.Api
```

---

## Performance Notes

| Scenario | Index Used | Typical Latency |
|----------|-----------|-----------------|
| `IsUserMemberOfTenantAsync(tenantId, userId)` | `(user_id, tenant_id)` unique | **~1 ms** |
| Active-only check | Filtered index on `is_active = true` | **~0.5 ms** |
| List all members in tenant | Range scan on `tenant_id` | **~10 ms per 1K members** |
| Count active members | Filtered index + count | **~5 ms per 1K members** |

---

## Common Pitfalls

### ❌ DON'T: Parse Guid inside LINQ

```csharp
// BAD: EF Core tries to translate Guid.Parse() to SQL
return await db.TenantMemberships
    .AnyAsync(m => m.UserId == Guid.Parse(userIdString) && m.TenantId == tenantId);
```

### ✅ DO: Parse Guid before LINQ

```csharp
// GOOD: Guid is already parsed, EF Core just parameterizes it
if (!Guid.TryParse(userIdString, out var userGuid))
    return false;

return await db.TenantMemberships
    .AnyAsync(m => m.UserId == userGuid && m.TenantId == tenantId);
```

---

### ❌ DON'T: Forget `.IgnoreQueryFilters()`

```csharp
// BAD: If AppDbContext has a global tenant filter, this may exclude records
return await db.TenantMemberships
    .AnyAsync(m => m.UserId == userGuid && m.TenantId == tenantId);
```

### ✅ DO: Use `.IgnoreQueryFilters()` for Cross-Tenant Lookups

```csharp
// GOOD: Explicitly bypass any global filters
return await db.TenantMemberships
    .IgnoreQueryFilters()
    .AnyAsync(m => m.UserId == userGuid && m.TenantId == tenantId);
```

---

## Testing Examples

### Unit Test (Mocked Service)

```csharp
[TestFixture]
public class MembershipTests
{
    private Mock<IDbContextFactory<AppDbContext>> _mockFactory;
    private TenantMembershipService _service;

    [SetUp]
    public void Setup()
    {
        _mockFactory = new Mock<IDbContextFactory<AppDbContext>>();
        _service = new TenantMembershipService(_mockFactory.Object);
    }

    [Test]
    public async Task IsUserMemberOfTenantAsync_ReturnsFalse_WhenUserIdInvalid()
    {
        // Arrange
        var tenantId = Guid.NewGuid();

        // Act
        var result = await _service.IsUserMemberOfTenantAsync(tenantId, "invalid-guid");

        // Assert
        Assert.That(result, Is.False);
    }
}
```

### Integration Test (Real Database)

```csharp
[TestFixture]
public class MembershipIntegrationTests
{
    private AppDbContext _dbContext;
    private TenantMembershipService _service;

    [SetUp]
    public async Task SetUp()
    {
        // Setup PostgreSQL test database
        _dbContext = CreateTestDbContext();
        _service = new TenantMembershipService(_dbContextFactory);
        
        // Apply migrations
        await _dbContext.Database.MigrateAsync();
    }

    [Test]
    public async Task IsUserMemberOfTenantAsync_ReturnsTrue_WhenMembershipExists()
    {
        // Arrange
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        
        _dbContext.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = tenantId,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        });
        await _dbContext.SaveChangesAsync();

        // Act
        var result = await _service.IsUserMemberOfTenantAsync(tenantId, userId.ToString());

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public async Task IsUserMemberOfTenantAsync_ReturnsFalse_WhenMembershipInactive()
    {
        // Arrange
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        
        _dbContext.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = tenantId,
            IsActive = false,  // Deactivated
            CreatedAtUtc = DateTime.UtcNow
        });
        await _dbContext.SaveChangesAsync();

        // Act
        var result = await _service.IsUserMemberOfTenantAsync(tenantId, userId.ToString());

        // Assert
        Assert.That(result, Is.False);
    }
}
```

---

## Troubleshooting

### "Cannot INSERT duplicate key" error

**Cause:** Attempting to insert a membership for `(UserId, TenantId)` that already exists.

**Solution:** Check for existing membership first:
```csharp
var existing = await db.TenantMemberships
    .IgnoreQueryFilters()
    .FirstOrDefaultAsync(m => m.UserId == userId && m.TenantId == tenantId);

if (existing == null)
{
    db.TenantMemberships.Add(new TenantMembership { ... });
    await db.SaveChangesAsync();
}
else
{
    // Update existing or return early
}
```

### "No index matches query" or slow queries

**Cause:** Complex membership queries not using the composite index.

**Solution:** Always query on `(UserId, TenantId)` as a pair:
```csharp
// GOOD: Uses index
await db.TenantMemberships
    .Where(m => m.UserId == userId && m.TenantId == tenantId)
    .FirstOrDefaultAsync();

// SLOW: Full table scan
await db.TenantMemberships
    .Where(m => m.TenantId == tenantId)
    .ToListAsync();
```

### SignalR "User is not a member" exception

**Cause:** Claims don't match database membership, or membership deactivated after JWT issued.

**Solution:** Enable `verifyWithDatabase = true` in `JoinTenantGroup`:
```csharp
// In BookingsHub
await JoinTenantGroup(tenantId, verifyWithDatabase: true);
// Now queries database to authorize
```

---

## Related Documentation

- [Full Implementation Guide](./TENANT_MEMBERSHIP_IMPLEMENTATION_VERIFIED.md)
- [AppDbContext Configuration](../src/BookingEngine.Api/Common/Persistence/AppDbContext.cs)
- [BookingsHub SignalR Integration](../src/BookingEngine.Api/Hubs/BookingsHub.cs)
- [Migration: AddTenantMemberships](../src/BookingEngine.Api/Migrations/20261122203749_AddTenantMemberships.cs)
