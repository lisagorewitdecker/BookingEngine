using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.RateLimiting;
using BookingEngine.Api.Features.Bookings.CreateBooking;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BookingEngine.IntegrationTests;

[Collection(BookingEngineTestCollection.Name)]
public sealed class RateLimitingTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task BookingLimit_ReturnsProblemDetailsAndRejectsUnknownTenantBeforeLookup()
    {
        using var rateLimitedFactory = CreateRateLimitedFactory(slotLimit: 120, bookingLimit: 2);
        using var client = rateLimitedFactory.CreateClient();
        var (tenantId, resourceId, targetDate) = await SeedTenantResourceAndScheduleAsync();
        var dayStartUtc = targetDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        using var first = await PostBookingAsync(client, tenantId, resourceId, dayStartUtc.AddHours(10));
        using var second = await PostBookingAsync(client, tenantId, resourceId, dayStartUtc.AddHours(12));
        using var overLimit = await PostBookingAsync(client, Guid.NewGuid(), resourceId, dayStartUtc.AddHours(14));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, overLimit.StatusCode);
        Assert.Equal("application/problem+json", overLimit.Content.Headers.ContentType?.MediaType);

        var retryAfter = Assert.Single(overLimit.Headers.GetValues("Retry-After"));
        Assert.True(int.TryParse(retryAfter, NumberStyles.None, CultureInfo.InvariantCulture, out var retryAfterSeconds));
        Assert.True(retryAfterSeconds > 0);

        using var problem = JsonDocument.Parse(await overLimit.Content.ReadAsStringAsync());
        var root = problem.RootElement;
        Assert.Equal("Too Many Requests", root.GetProperty("title").GetString());
        Assert.Equal(StatusCodes.Status429TooManyRequests, root.GetProperty("status").GetInt32());
        Assert.Equal("POST /api/bookings", root.GetProperty("instance").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("traceId").GetString()));
        Assert.Contains($"Try again in {retryAfterSeconds} seconds", root.GetProperty("detail").GetString());
        Assert.Equal(2, await CountBookingsAsync(tenantId, resourceId));
    }

    [Fact]
    public async Task SlotLookupLimit_IsIndependentFromBookingLimit()
    {
        using var rateLimitedFactory = CreateRateLimitedFactory(slotLimit: 1, bookingLimit: 2);
        using var client = rateLimitedFactory.CreateClient();
        var (tenantId, resourceId, targetDate) = await SeedTenantResourceAndScheduleAsync();
        var dayStartUtc = targetDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        using var firstBooking = await PostBookingAsync(client, tenantId, resourceId, dayStartUtc.AddHours(10));
        using var secondBooking = await PostBookingAsync(client, tenantId, resourceId, dayStartUtc.AddHours(12));
        using var firstSlotLookup = await GetSlotsAsync(client, tenantId, resourceId, targetDate);
        using var secondSlotLookup = await GetSlotsAsync(client, tenantId, resourceId, targetDate);

        Assert.Equal(HttpStatusCode.Created, firstBooking.StatusCode);
        Assert.Equal(HttpStatusCode.Created, secondBooking.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstSlotLookup.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, secondSlotLookup.StatusCode);
    }

    [Fact]
    public async Task DisabledRateLimiting_AllowsRequestsAboveConfiguredLimit()
    {
        using var rateLimitedFactory = CreateRateLimitedFactory(slotLimit: 1, bookingLimit: 1, enabled: false);
        using var client = rateLimitedFactory.CreateClient();
        var (tenantId, resourceId, targetDate) = await SeedTenantResourceAndScheduleAsync();
        var dayStartUtc = targetDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        using var first = await PostBookingAsync(client, tenantId, resourceId, dayStartUtc.AddHours(10));
        using var second = await PostBookingAsync(client, tenantId, resourceId, dayStartUtc.AddHours(12));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
    }

    [Fact]
    public void InvalidPermitLimit_FailsHostStartup()
    {
        using var invalidFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("RateLimiting:SlotLookupPermitLimit", "0"));

        var exception = Assert.ThrowsAny<Exception>(() => invalidFactory.CreateClient());

        Assert.Contains(nameof(PublicRateLimitOptions.SlotLookupPermitLimit), exception.ToString(), StringComparison.Ordinal);
    }

    private WebApplicationFactory<Program> CreateRateLimitedFactory(
        int slotLimit,
        int bookingLimit,
        bool enabled = true) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:Enabled", enabled.ToString());
            builder.UseSetting("RateLimiting:SlotLookupPermitLimit", slotLimit.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("RateLimiting:BookingCreatePermitLimit", bookingLimit.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("RateLimiting:WindowSeconds", "60");
        });

    private static async Task<HttpResponseMessage> PostBookingAsync(
        HttpClient client,
        Guid tenantId,
        Guid resourceId,
        DateTime startUtc)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/bookings")
        {
            Content = JsonContent.Create(new CreateBookingRequest(
                resourceId,
                $"rate-limit-{Guid.NewGuid():N}@example.com",
                startUtc,
                startUtc.AddHours(1)))
        };
        request.Headers.Add("X-Tenant-Id", tenantId.ToString());
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> GetSlotsAsync(
        HttpClient client,
        Guid tenantId,
        Guid resourceId,
        DateOnly targetDate)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/availability/slots?resourceId={resourceId}&date={targetDate:yyyy-MM-dd}");
        request.Headers.Add("X-Tenant-Id", tenantId.ToString());

        return await client.SendAsync(request);
    }

    private async Task<(Guid TenantId, Guid ResourceId, DateOnly TargetDate)> SeedTenantResourceAndScheduleAsync()
    {
        var tenantId = Guid.NewGuid();
        var resourceId = Guid.NewGuid();
        var targetDate = GetUpcomingMonday();

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var tenant = Tenant.Create("Rate Limit Tenant", $"rate-limit-{Guid.NewGuid():N}", "UTC", DateTime.UtcNow);
        typeof(Tenant).GetProperty(nameof(Tenant.Id))!.SetValue(tenant, tenantId);
        dbContext.Tenants.Add(tenant);

        var resource = Resource.Create(tenantId, "Rate Limit Resource", ResourceType.Room);
        typeof(Resource).GetProperty(nameof(Resource.Id))!.SetValue(resource, resourceId);
        dbContext.Resources.Add(resource);

        dbContext.AvailabilitySchedules.Add(AvailabilitySchedule.Create(
            tenantId,
            resourceId,
            DayOfWeek.Monday,
            new TimeOnly(9, 0),
            new TimeOnly(17, 0)));
        await dbContext.SaveChangesAsync();

        return (tenantId, resourceId, targetDate);
    }

    private async Task<int> CountBookingsAsync(Guid tenantId, Guid resourceId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return await dbContext.Bookings
            .IgnoreQueryFilters()
            .CountAsync(booking => booking.TenantId == tenantId && booking.ResourceId == resourceId);
    }

    private static DateOnly GetUpcomingMonday()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var daysUntilMonday = ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0)
        {
            daysUntilMonday = 7;
        }

        return today.AddDays(daysUntilMonday);
    }
}