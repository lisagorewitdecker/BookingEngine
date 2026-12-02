using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BookingEngine.IntegrationTests.Bookings;

[Collection(BookingEngineTestCollection.Name)]
public sealed class CreateBookingOverlapTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task CreateBooking_WhenCleanupBufferRunsIntoExistingBooking_ReturnsSlotConflict()
    {
        // Arrange: 15-minute cleanup buffer; 10:00-10:30 is already booked (occupied until 10:45)
        var (tenantId, resourceId, dayStart) = await SeedTenantAndResourceAsync(bufferMinutesAfter: 15);
        var existing = await PostBookingAsync(tenantId, resourceId, dayStart.AddHours(10), dayStart.AddHours(10.5));
        Assert.Equal(HttpStatusCode.Created, existing.StatusCode);

        // Act: 09:30-10:00 needs the room until 10:15 for cleanup
        var response = await PostBookingAsync(tenantId, resourceId, dayStart.AddHours(9.5), dayStart.AddHours(10));

        // Assert
        await AssertSlotConflictAsync(response);
        Assert.Equal(1, await CountBookingsAsync(tenantId, resourceId));
    }

    [Fact]
    public async Task CreateBooking_WhenTimesPartiallyOverlapExistingBooking_ReturnsSlotConflict()
    {
        var (tenantId, resourceId, dayStart) = await SeedTenantAndResourceAsync();
        var existing = await PostBookingAsync(tenantId, resourceId, dayStart.AddHours(10), dayStart.AddHours(11));
        Assert.Equal(HttpStatusCode.Created, existing.StatusCode);

        var response = await PostBookingAsync(tenantId, resourceId, dayStart.AddHours(10.5), dayStart.AddHours(11.5));

        await AssertSlotConflictAsync(response);
        Assert.Equal(1, await CountBookingsAsync(tenantId, resourceId));
    }

    [Fact]
    public async Task CreateBooking_WhenBackToBackWithExistingBooking_Succeeds()
    {
        var (tenantId, resourceId, dayStart) = await SeedTenantAndResourceAsync(bufferMinutesAfter: 15);
        var existing = await PostBookingAsync(tenantId, resourceId, dayStart.AddHours(10), dayStart.AddHours(10.5));
        Assert.Equal(HttpStatusCode.Created, existing.StatusCode);

        // 10:45 is exactly where the first booking's cleanup ends; 09:15-09:45 ends its cleanup at 10:00
        var after = await PostBookingAsync(tenantId, resourceId, dayStart.AddHours(10.75), dayStart.AddHours(11.25));
        var before = await PostBookingAsync(tenantId, resourceId, dayStart.AddHours(9.25), dayStart.AddHours(9.75));

        Assert.Equal(HttpStatusCode.Created, after.StatusCode);
        Assert.Equal(HttpStatusCode.Created, before.StatusCode);
        Assert.Equal(3, await CountBookingsAsync(tenantId, resourceId));
    }

    [Fact]
    public async Task CreateBooking_WhenConcurrentRequestsOverlapWithDifferentTimes_AllowsOnlyOne()
    {
        // Repeated with fresh resources because the outcome depends on how the inserts interleave
        for (var round = 0; round < 10; round++)
        {
            // Arrange: sixteen one-hour requests starting three minutes apart, so no two are identical but all overlap
            const int requestCount = 16;
            var (tenantId, resourceId, dayStart) = await SeedTenantAndResourceAsync();
            var tasks = Enumerable.Range(0, requestCount).Select(index =>
            {
                var start = dayStart.AddHours(10).AddMinutes(index * 3);
                return PostBookingAsync(tenantId, resourceId, start, start.AddHours(1));
            });

            // Act
            var responses = await Task.WhenAll(tasks);

            // Assert
            var statusCodes = string.Join(", ", responses.Select(response => (int)response.StatusCode));
            Assert.True(
                responses.Count(response => response.StatusCode == HttpStatusCode.Created) == 1 &&
                responses.Count(response => response.StatusCode == HttpStatusCode.Conflict) == requestCount - 1,
                $"Round {round}: expected one 201 and {requestCount - 1} 409 responses but got {statusCodes}.");
            Assert.Equal(1, await CountBookingsAsync(tenantId, resourceId));
        }
    }

    [Fact]
    public async Task Database_WhenOverlappingBookingIsInsertedDirectly_RejectsItWithExclusionViolation()
    {
        // Arrange: bypass the handler so only the database constraint can stop the second row
        var (tenantId, resourceId, dayStart) = await SeedTenantAndResourceAsync();

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var resource = await dbContext.Resources.IgnoreQueryFilters().SingleAsync(r => r.Id == resourceId);

        dbContext.Bookings.Add(CreateBooking(tenantId, resource, dayStart.AddHours(13), dayStart.AddHours(14)));
        await dbContext.SaveChangesAsync();

        // Act
        dbContext.Bookings.Add(CreateBooking(tenantId, resource, dayStart.AddHours(13.5), dayStart.AddHours(14.5)));
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync());

        // Assert
        var postgresException = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.ExclusionViolation, postgresException.SqlState);
        Assert.Equal(BookingOverlapConstraint.Name, postgresException.ConstraintName);
    }

    private static Booking CreateBooking(Guid tenantId, Resource resource, DateTime startUtc, DateTime endUtc) =>
        Booking.Create(
            tenantId,
            resource,
            $"direct-{Guid.NewGuid():N}@example.com",
            Guid.NewGuid().ToString(),
            startUtc,
            endUtc,
            DateTime.UtcNow);

    private async Task<HttpResponseMessage> PostBookingAsync(
        Guid tenantId,
        Guid resourceId,
        DateTime startUtc,
        DateTime endUtc)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());

        return await client.PostAsJsonAsync("/api/bookings", new
        {
            ResourceId = resourceId,
            CustomerEmail = $"cust-{Guid.NewGuid():N}@example.com",
            StartUtc = startUtc,
            EndUtc = endUtc
        });
    }

    private static async Task AssertSlotConflictAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"Expected 409 but got {(int)response.StatusCode}: {body}");

        using var problem = JsonDocument.Parse(body);
        Assert.Equal("booking.slot_conflict", problem.RootElement.GetProperty("code").GetString());
    }

    private async Task<int> CountBookingsAsync(Guid tenantId, Guid resourceId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await dbContext.Bookings
            .IgnoreQueryFilters()
            .CountAsync(b => b.TenantId == tenantId && b.ResourceId == resourceId);
    }

    private async Task<(Guid TenantId, Guid ResourceId, DateTime DayStartUtc)> SeedTenantAndResourceAsync(
        int bufferMinutesAfter = 0)
    {
        var tenantId = Guid.NewGuid();
        var resourceId = Guid.NewGuid();

        // Pick an upcoming Monday (UTC) so DayOfWeek matches the schedule deterministically
        var now = DateTime.UtcNow;
        int daysUntilMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0) daysUntilMonday = 7;
        var dayStart = DateTime.SpecifyKind(now.Date.AddDays(daysUntilMonday), DateTimeKind.Utc);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var tenant = Tenant.Create("Test Tenant", $"test-{Guid.NewGuid().ToString()[..8]}", "UTC", DateTime.UtcNow);
        typeof(Tenant).GetProperty(nameof(Tenant.Id))!.SetValue(tenant, tenantId);
        dbContext.Tenants.Add(tenant);

        var resource = Resource.Create(
            tenantId,
            "Test Resource",
            ResourceType.Room,
            bufferMinutesAfter: bufferMinutesAfter);
        typeof(Resource).GetProperty(nameof(Resource.Id))!.SetValue(resource, resourceId);
        dbContext.Resources.Add(resource);

        dbContext.AvailabilitySchedules.Add(AvailabilitySchedule.Create(
            tenantId,
            resourceId,
            DayOfWeek.Monday,
            new TimeOnly(9, 0),
            new TimeOnly(17, 0)));
        await dbContext.SaveChangesAsync();

        return (tenantId, resourceId, dayStart);
    }
}
