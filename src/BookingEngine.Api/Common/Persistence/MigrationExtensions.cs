using BookingEngine.Api.Common.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BookingEngine.Api.Common.Persistence;

public static class MigrationExtensions
{
    public static async Task ApplyMigrationsAsync(this WebApplication app, bool seedTestData)
    {
        // Create a new service scope and explicitly set ITenantContext to null
        // by temporarily registering a null-tenant context factory
        using var scope = app.Services.CreateScope();
        
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<IServiceProvider>>();
        var startupLogger = scope.ServiceProvider
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("BookingEngine.Api.StartupMigrations");
        
        // Get the DbContext directly - it will use the null ITenantContext from DI
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await dbContext.MigrateWithRetryAsync(startupLogger, app.Lifetime.ApplicationStopping);
        
        // Seed test data for development
        if (seedTestData)
        {
            await SeedTestDataAsync(dbContext, logger);
            await EnsureDevelopmentMembershipAsync(dbContext, logger);
        }
    }

    private static async Task EnsureDevelopmentMembershipAsync(AppDbContext dbContext, ILogger logger)
    {
        var testTenant = await dbContext.Tenants
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(tenant => tenant.Slug == "test-tenant");
        if (testTenant is null)
        {
            logger.LogWarning("Development membership was not seeded because the test tenant does not exist");
            return;
        }

        var membership = await dbContext.TenantMemberships
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(candidate =>
                candidate.TenantId == testTenant.Id && candidate.UserId == DevelopmentIdentity.UserId);
        if (membership is not null)
        {
            if (membership.Role == "Admin" && membership.IsActive)
            {
                return;
            }

            membership.Role = "Admin";
            membership.IsActive = true;
            await dbContext.SaveChangesAsync();
            return;
        }

        membership = new TenantMembership
        {
            Id = Guid.NewGuid(),
            TenantId = testTenant.Id,
            UserId = DevelopmentIdentity.UserId,
            Role = "Admin",
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        dbContext.TenantMemberships.Add(membership);

        try
        {
            await dbContext.SaveChangesAsync();
            logger.LogInformation("Seeded development admin membership for tenant {TenantId}", testTenant.Id);
        }
        catch (DbUpdateException exception) when
            (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            logger.LogInformation("Development admin membership already exists for tenant {TenantId}", testTenant.Id);
        }
    }
    
    private static async Task SeedTestDataAsync(AppDbContext dbContext, ILogger logger)
    {
        // Check if test data already exists
        if (await dbContext.Tenants.AnyAsync())
        {
            return; // Data already seeded
        }
        
        try
        {
            // Create test tenant using factory method
            var testTenant = Tenant.Create(
                name: "Test Tenant",
                slug: "test-tenant",
                ianaTimezone: "America/Los_Angeles",
                utcNow: DateTime.UtcNow
            );
            
            dbContext.Tenants.Add(testTenant);
            await dbContext.SaveChangesAsync();
            
            logger.LogInformation("✅ Created test tenant with ID: {TenantId}", testTenant.Id);
            
            // Create test resource using factory method
            var testResource = Resource.Create(
                tenantId: testTenant.Id,
                name: "Test Meeting Room",
                resourceType: ResourceType.Room,
                capacity: 10,
                bufferMinutesAfter: 15
            );
            
            dbContext.Resources.Add(testResource);
            await dbContext.SaveChangesAsync();
            
            logger.LogInformation("✅ Created test resource with ID: {ResourceId} for tenant {TenantId}", 
                testResource.Id, testTenant.Id);
            
            // Create availability schedules for all days of the week (Monday=1 to Sunday=0)
            // With business hours 09:00-17:00 local time
            for (int dayOfWeek = 0; dayOfWeek < 7; dayOfWeek++)
            {
                var schedule = AvailabilitySchedule.Create(
                    tenantId: testTenant.Id,
                    resourceId: testResource.Id,
                    dayOfWeek: (DayOfWeek)dayOfWeek,
                    startLocalTime: new TimeOnly(9, 0), // 9 AM local
                    endLocalTime: new TimeOnly(17, 0) // 5 PM local
                );
                
                dbContext.AvailabilitySchedules.Add(schedule);
            }
            
            await dbContext.SaveChangesAsync();
            
            logger.LogInformation("✅ Created availability schedules (Mon-Sun, 09:00-17:00 local time) for resource {ResourceId}", 
                testResource.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "⚠️  Failed to seed test data (may already exist)");
        }
    }
}
