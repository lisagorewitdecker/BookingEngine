using System.Net;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Features.Availability.GetAvailableSlots;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BookingEngine.IntegrationTests.Features.Availability;

[Collection(BookingEngineTestCollection.Name)]
public sealed class GetAvailableSlotsEndpointTests(BookingEngineWebAppFactory factory)
{
    private static readonly TimeZoneInfo PacificTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    [Fact]
    public async Task GetAvailableSlots_WithValidResourceAndSchedule_ReturnsSlots()
    {
        // Arrange: Seed tenant, resource, and schedule
        var (tenantId, resourceId, targetDate) = await SeedTenantResourceAndScheduleAsync();

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());

        // Act
        var response = await client.GetAsync($"/api/availability/slots?resourceId={resourceId}&date={targetDate:yyyy-MM-dd}");

        // Assert
        Assert.True(response.IsSuccessStatusCode, $"Expected success but got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(result);
        Assert.Equal("America/Los_Angeles", result.TimeZone);
        Assert.NotEmpty(result.Slots);
        Assert.Equal(new TimeOnly(9, 0), TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(result.Slots[0].StartTime, PacificTimeZone).DateTime));
    }

    [Fact]
    public async Task GetAvailableSlots_WhenRequestingToday_ExcludesSlotsBeforeMinimumLeadTime()
    {
        var targetDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, PacificTimeZone).DateTime);
        var (tenantId, resourceId, _) = await SeedTenantResourceAndScheduleAsync(
            targetDate,
            TimeOnly.MinValue,
            new TimeOnly(23, 59));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());

        var earliestBookableStart = DateTimeOffset.UtcNow.AddMinutes(15);
        var response = await client.GetAsync($"/api/availability/slots?resourceId={resourceId}&date={targetDate:yyyy-MM-dd}");

        Assert.True(response.IsSuccessStatusCode, $"Expected success but got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var result = await response.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(result);

        Assert.All(result.Slots, slot => Assert.True(
            slot.StartTime >= earliestBookableStart,
            $"Slot {slot.StartTime:O} starts before the 15-minute minimum lead time {earliestBookableStart:O}."));
    }

    [Fact]
    public async Task GetAvailableSlots_WhenResourceHasCleanupBuffer_ExcludesSlotsThatRunPastScheduleEnd()
    {
        var targetDate = GetUpcomingMonday();
        var scheduleStart = new TimeOnly(9, 0);
        var scheduleEnd = new TimeOnly(17, 0);
        var (tenantId, resourceId, _) = await SeedTenantResourceAndScheduleAsync(
            targetDate,
            scheduleStart,
            scheduleEnd,
            bufferMinutesAfter: 15);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());

        var response = await client.GetAsync($"/api/availability/slots?resourceId={resourceId}&date={targetDate:yyyy-MM-dd}");

        Assert.True(response.IsSuccessStatusCode, $"Expected success but got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var result = await response.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(result);

        Assert.NotEmpty(result.Slots);
        var scheduleEndUtc = new DateTimeOffset(targetDate.ToDateTime(scheduleEnd), PacificTimeZone.GetUtcOffset(targetDate.ToDateTime(scheduleEnd)))
            .ToUniversalTime();
        Assert.All(result.Slots, slot => Assert.True(
            slot.EndTime.AddMinutes(15) <= scheduleEndUtc,
            $"Slot {slot.StartTime:O}-{slot.EndTime:O} plus its 15-minute cleanup buffer extends beyond {scheduleEndUtc:O}."));
    }

    private async Task<(Guid TenantId, Guid ResourceId, DateOnly TargetDate)> SeedTenantResourceAndScheduleAsync(
        DateOnly? requestedDate = null,
        TimeOnly? startTime = null,
        TimeOnly? endTime = null,
        int bufferMinutesAfter = 0)
    {
        var tenantId = Guid.NewGuid();
        var resourceId = Guid.NewGuid();

        var targetDate = requestedDate ?? GetUpcomingMonday();
        var scheduleStart = startTime ?? new TimeOnly(9, 0);
        var scheduleEnd = endTime ?? new TimeOnly(17, 0);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Seed tenant
        var uniqueSlug = $"test-{Guid.NewGuid().ToString()[..8]}";
        var tenant = Tenant.Create("Test Tenant", uniqueSlug, "America/Los_Angeles", DateTime.UtcNow);
        typeof(Tenant).GetProperty(nameof(Tenant.Id))!.SetValue(tenant, tenantId);
        dbContext.Tenants.Add(tenant);

        // Seed resource
        var resource = Resource.Create(
            tenantId,
            "Test Resource",
            ResourceType.Room,
            bufferMinutesAfter: bufferMinutesAfter);
        typeof(Resource).GetProperty(nameof(Resource.Id))!.SetValue(resource, resourceId);
        dbContext.Resources.Add(resource);

        // Seed availability schedule for the target day
        var schedule = AvailabilitySchedule.Create(
            tenantId,
            resourceId,
            targetDate.DayOfWeek,
            scheduleStart,
            scheduleEnd);

        dbContext.AvailabilitySchedules.Add(schedule);
        await dbContext.SaveChangesAsync();

        return (tenantId, resourceId, targetDate);
    }

    private static DateOnly GetUpcomingMonday()
    {
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, PacificTimeZone);
        int daysUntilMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0) daysUntilMonday = 7;

        return DateOnly.FromDateTime(now.Date.AddDays(daysUntilMonday));
    }
}
