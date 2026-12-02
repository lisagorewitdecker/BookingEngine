using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Features.Admin.Members;
using BookingEngine.Api.Features.Admin.Resources;
using BookingEngine.Api.Features.Admin.Tenants;
using BookingEngine.Api.Features.Admin.Tokens;
using BookingEngine.Api.Features.Admin.Availability;
using BookingEngine.Api.Features.Availability.GetAvailableSlots;
using BookingEngine.Api.Features.Bookings.CreateBooking;
using BookingEngine.Api.Features.Dashboard;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BookingEngine.IntegrationTests;

[Collection(BookingEngineTestCollection.Name)]
public sealed class DashboardApiTests(BookingEngineWebAppFactory factory)
{
    private const string AdminKey = "integration-tests-admin-key-with-at-least-32-bytes";

    [Fact]
    public async Task CancelledBooking_AllowsTheSameSlotToBeBookedAgain()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, userId) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);
        var startUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(3).AddHours(15), DateTimeKind.Utc);
        var booking = new CreateBookingRequest(
            resourceId,
            "first@example.com",
            startUtc,
            startUtc.AddHours(1));

        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var createResponse = await client.PostAsJsonAsync("/api/bookings", booking);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateBookingResponse>();
        Assert.NotNull(created);

        using var cancelResponse = await client.PostAsJsonAsync(
            $"/api/dashboard/bookings/{created.BookingId}/cancel",
            new { reason = "Customer requested cancellation" });
        Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
        var cancelled = await cancelResponse.Content.ReadFromJsonAsync<DashboardCancelResponse>();
        Assert.NotNull(cancelled);
        Assert.Equal("Customer requested cancellation", cancelled.CancellationReason);
        Assert.NotNull(cancelled.CancelledAtUtc);
        Assert.Equal(userId, cancelled.CancelledByUserId);

        using var repeatCancelResponse = await client.PostAsJsonAsync(
            $"/api/dashboard/bookings/{created.BookingId}/cancel",
            new { reason = "Duplicate cancellation" });
        Assert.Equal(HttpStatusCode.OK, repeatCancelResponse.StatusCode);
        var repeatedCancellation = await repeatCancelResponse.Content.ReadFromJsonAsync<DashboardCancelResponse>();
        Assert.NotNull(repeatedCancellation);
        Assert.Equal(cancelled.CancellationReason, repeatedCancellation.CancellationReason);
        Assert.Equal(cancelled.CancelledAtUtc, repeatedCancellation.CancelledAtUtc);
        Assert.Equal(cancelled.CancelledByUserId, repeatedCancellation.CancelledByUserId);
        Assert.Equal(1, await CountCancellationEventsAsync(created.BookingId));
        var cancellationPayload = await GetCancellationEventPayloadAsync(created.BookingId);
        Assert.Contains("\"startUtc\"", cancellationPayload, StringComparison.Ordinal);
        Assert.Contains("\"endUtc\"", cancellationPayload, StringComparison.Ordinal);
        Assert.Contains("\"cancelledByUserId\"", cancellationPayload, StringComparison.Ordinal);

        using var invalidRepeatCancelResponse = await client.PostAsJsonAsync(
            $"/api/dashboard/bookings/{created.BookingId}/cancel",
            new { reason = "" });
        Assert.Equal(HttpStatusCode.BadRequest, invalidRepeatCancelResponse.StatusCode);

        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var replacement = booking with { CustomerEmail = "second@example.com" };
        using var rebookResponse = await client.PostAsJsonAsync("/api/bookings", replacement);

        Assert.Equal(HttpStatusCode.Created, rebookResponse.StatusCode);

        using var cancelledBookingsResponse = await client.GetAsync(
            $"/api/dashboard/bookings?status=Cancelled&resourceId={resourceId}&limit=1");
        Assert.Equal(HttpStatusCode.OK, cancelledBookingsResponse.StatusCode);
        var cancelledBookings = await cancelledBookingsResponse.Content.ReadFromJsonAsync<DashboardBookingListResponse>();
        Assert.NotNull(cancelledBookings);
        Assert.False(cancelledBookings.Truncated);
        Assert.Single(cancelledBookings.Bookings);
        Assert.Equal(created.BookingId, cancelledBookings.Bookings[0].BookingId);
        Assert.Equal(cancelled.CancelledAtUtc, cancelledBookings.Bookings[0].CancelledAtUtc);
        Assert.Equal(userId, cancelledBookings.Bookings[0].CancelledByUserId);
    }

    [Fact]
    public async Task AdminCanCancelBookingWithinTwoHoursOfItsStart()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);
        var bookingId = await CreateStoredBookingAsync(tenantId, resourceId, DateTime.UtcNow.AddHours(1));

        using var response = await client.PostAsJsonAsync(
            $"/api/dashboard/bookings/{bookingId}/cancel",
            new { reason = "Last-minute change" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AdminCannotCancelBookingThatHasStarted()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);
        var bookingId = await CreateStoredBookingAsync(tenantId, resourceId, DateTime.UtcNow.AddHours(1));

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var startedAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await dbContext.Bookings.IgnoreQueryFilters()
                .Where(booking => booking.Id == bookingId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(booking => booking.StartUtc, startedAtUtc));
        }

        using var response = await client.PostAsJsonAsync(
            $"/api/dashboard/bookings/{bookingId}/cancel",
            new { reason = "Too late" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task AdminCannotCancelAnotherTenantsBooking()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, _, _) = await ProvisionDashboardAdminAsync(adminClient);
        var bookingId = await CreateStoredBookingAsync(
            tenantId, resourceId, DateTime.UtcNow.Date.AddDays(3).AddHours(15));
        var (otherTenantId, _, otherToken, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var otherTenantClient = CreateDashboardClient(otherTenantId, otherToken);

        using var response = await otherTenantClient.PostAsJsonAsync(
            $"/api/dashboard/bookings/{bookingId}/cancel",
            new { reason = "Cross-tenant attempt" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AdminCannotCancelCompletedBooking()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);
        var bookingId = await CreateStoredBookingAsync(tenantId, resourceId, DateTime.UtcNow.AddHours(1));

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Bookings.IgnoreQueryFilters()
                .Where(booking => booking.Id == bookingId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(booking => booking.Status, BookingStatus.Completed));
        }

        using var response = await client.PostAsJsonAsync(
            $"/api/dashboard/bookings/{bookingId}/cancel",
            new { reason = "Too late" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task ConcurrentAdminsCancellingTheSameBookingBothSucceed()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, firstToken, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var secondMemberResponse = await adminClient.PostAsJsonAsync(
            $"/admin/tenants/{tenantId}/members",
            new UpsertMemberRequest(null, "Admin"));
        Assert.Equal(HttpStatusCode.Created, secondMemberResponse.StatusCode);
        var secondMember = await secondMemberResponse.Content.ReadFromJsonAsync<UpsertMemberResponse>();
        Assert.NotNull(secondMember);
        using var secondTokenResponse = await adminClient.PostAsJsonAsync(
            $"/admin/tenants/{tenantId}/tokens",
            new IssueTokenRequest(secondMember.UserId));
        Assert.Equal(HttpStatusCode.OK, secondTokenResponse.StatusCode);
        var secondToken = await secondTokenResponse.Content.ReadFromJsonAsync<IssueTokenResponse>();
        Assert.NotNull(secondToken);

        var bookingId = await CreateStoredBookingAsync(
            tenantId, resourceId, DateTime.UtcNow.Date.AddDays(3).AddHours(15));
        using var firstAdmin = CreateDashboardClient(tenantId, firstToken);
        using var secondAdmin = CreateDashboardClient(tenantId, secondToken.AccessToken);
        var firstTask = firstAdmin.PostAsJsonAsync(
            $"/api/dashboard/bookings/{bookingId}/cancel",
            new { reason = "First administrator" });
        var secondTask = secondAdmin.PostAsJsonAsync(
            $"/api/dashboard/bookings/{bookingId}/cancel",
            new { reason = "Second administrator" });
        var responses = await Task.WhenAll(firstTask, secondTask);
        using var firstResponse = responses[0];
        using var secondResponse = responses[1];

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var firstCancellation = await firstResponse.Content.ReadFromJsonAsync<DashboardCancelResponse>();
        var secondCancellation = await secondResponse.Content.ReadFromJsonAsync<DashboardCancelResponse>();
        Assert.NotNull(firstCancellation);
        Assert.NotNull(secondCancellation);
        Assert.Equal(firstCancellation.CancellationReason, secondCancellation.CancellationReason);
        Assert.Equal(firstCancellation.CancelledAtUtc, secondCancellation.CancelledAtUtc);
        Assert.Equal(firstCancellation.CancelledByUserId, secondCancellation.CancelledByUserId);
        Assert.Equal(1, await CountCancellationEventsAsync(bookingId));
    }

    [Fact]
    public async Task BookingsCursorPagesAllRowsAndCombinesWithFilters()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);
        var firstStartUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(3).AddHours(9), DateTimeKind.Utc);
        for (var index = 0; index < 5; index++)
        {
            await CreateStoredBookingAsync(tenantId, resourceId, firstStartUtc.AddHours(index * 2));
        }

        var bookingIds = new List<Guid>();
        var pageSizes = new List<int>();
        string? cursor = null;
        string? firstPageCursor = null;
        DashboardBookingListResponse? lastPage = null;
        do
        {
            var path = "/api/dashboard/bookings?limit=2";
            if (cursor is not null)
            {
                path += $"&cursor={Uri.EscapeDataString(cursor)}";
            }

            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadFromJsonAsync<DashboardBookingListResponse>();
            Assert.NotNull(page);
            Assert.Equal(page.NextCursor is not null, page.Truncated);
            firstPageCursor ??= page.NextCursor;
            pageSizes.Add(page.Bookings.Count);
            bookingIds.AddRange(page.Bookings.Select(booking => booking.BookingId));
            cursor = page.NextCursor;
            lastPage = page;
        } while (cursor is not null);

        Assert.Equal(5, bookingIds.Count);
        Assert.Equal(5, bookingIds.Distinct().Count());
        Assert.Equal(new[] { 2, 2, 1 }, pageSizes);
        Assert.NotNull(firstPageCursor);
        Assert.NotNull(lastPage);
        Assert.Null(lastPage.NextCursor);
        Assert.False(lastPage.Truncated);

        using var malformedCursorResponse = await client.GetAsync("/api/dashboard/bookings?cursor=not-a-valid-cursor");
        Assert.Equal(HttpStatusCode.BadRequest, malformedCursorResponse.StatusCode);

        using var filteredResponse = await client.GetAsync(
            $"/api/dashboard/bookings?limit=2&status=Confirmed&resourceId={resourceId}&cursor={Uri.EscapeDataString(firstPageCursor)}");
        Assert.Equal(HttpStatusCode.OK, filteredResponse.StatusCode);
        var filteredPage = await filteredResponse.Content.ReadFromJsonAsync<DashboardBookingListResponse>();
        Assert.NotNull(filteredPage);
        Assert.Equal(2, filteredPage.Bookings.Count);
        Assert.All(filteredPage.Bookings, booking =>
        {
            Assert.Equal("Confirmed", booking.Status);
            Assert.Equal(resourceId, booking.ResourceId);
            Assert.DoesNotContain(booking.BookingId, bookingIds.Take(2));
        });
        Assert.True(filteredPage.Truncated);
    }

    [Fact]
    public async Task DashboardEndpoints_RequireAuthenticationAndRequestedTenant()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, _, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var anonymousClient = factory.CreateClient();
        anonymousClient.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());
        using var anonymousResponse = await anonymousClient.GetAsync("/api/dashboard/session");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        using var mismatchedClient = CreateDashboardClient(Guid.NewGuid(), token);
        using var mismatchedResponse = await mismatchedClient.GetAsync("/api/dashboard/session");
        Assert.Equal(HttpStatusCode.Forbidden, mismatchedResponse.StatusCode);

        using var missingTenantClient = factory.CreateClient();
        missingTenantClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var missingTenantResponse = await missingTenantClient.GetAsync("/api/dashboard/session");
        Assert.Equal(HttpStatusCode.BadRequest, missingTenantResponse.StatusCode);
    }

    [Fact]
    public async Task AdminUpdatesResourceAndKeepsAvailability()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);

        using var updateResponse = await client.PutAsJsonAsync(
            $"/api/dashboard/resources/{resourceId}",
            new UpdateResourceRequest("Updated Room", ResourceType.Equipment, 4, 10, true));

        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<DashboardResourceResponse>();
        Assert.NotNull(updated);
        Assert.Equal("Updated Room", updated.Name);
        Assert.Equal("Equipment", updated.ResourceType);
        Assert.Equal(4, updated.Capacity);
        Assert.Equal(10, updated.BufferMinutesAfter);
        Assert.True(updated.IsActive);
        Assert.Equal(7, updated.Availability.Count);

        using var listResponse = await client.GetAsync("/api/dashboard/resources");
        var resources = await listResponse.Content.ReadFromJsonAsync<DashboardResourceResponse[]>();
        Assert.NotNull(resources);
        var listedResource = Assert.Single(resources, resource => resource.ResourceId == resourceId);
        Assert.Equal("Updated Room", listedResource.Name);
        Assert.Equal(10, listedResource.BufferMinutesAfter);
    }

    [Fact]
    public async Task AdminCannotUpdateAnotherTenantsResource()
    {
        using var adminClient = CreateAdminClient();
        var (_, resourceId, _, _) = await ProvisionDashboardAdminAsync(adminClient);
        var (otherTenantId, _, otherToken, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var otherTenantClient = CreateDashboardClient(otherTenantId, otherToken);

        using var response = await otherTenantClient.PutAsJsonAsync(
            $"/api/dashboard/resources/{resourceId}",
            new UpdateResourceRequest("Cross-tenant update", ResourceType.Room, 1, 0, true));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AdminDeactivatingResourceRemovesSlotsAndRejectsNewBookings()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);
        using var publicClient = factory.CreateClient();
        publicClient.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());

        var targetDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3));
        var startUtc = DateTime.SpecifyKind(targetDate.ToDateTime(new TimeOnly(15, 0)), DateTimeKind.Utc);
        using var activeSlotsResponse = await publicClient.GetAsync(
            $"/api/availability/slots?resourceId={resourceId}&date={targetDate:yyyy-MM-dd}&utcOffsetMinutes=0");
        Assert.Equal(HttpStatusCode.OK, activeSlotsResponse.StatusCode);
        var activeSlots = await activeSlotsResponse.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(activeSlots);
        Assert.NotEmpty(activeSlots.Slots);

        using var updateResponse = await client.PutAsJsonAsync(
            $"/api/dashboard/resources/{resourceId}",
            new UpdateResourceRequest("Dashboard Room", ResourceType.Room, 1, 0, false));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        using var inactiveSlotsResponse = await publicClient.GetAsync(
            $"/api/availability/slots?resourceId={resourceId}&date={targetDate:yyyy-MM-dd}&utcOffsetMinutes=0");
        Assert.Equal(HttpStatusCode.OK, inactiveSlotsResponse.StatusCode);
        var inactiveSlots = await inactiveSlotsResponse.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(inactiveSlots);
        Assert.Empty(inactiveSlots.Slots);

        publicClient.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var bookingResponse = await publicClient.PostAsJsonAsync(
            "/api/bookings",
            new CreateBookingRequest(resourceId, "inactive@example.com", startUtc, startUtc.AddHours(1)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bookingResponse.StatusCode);
        using var problem = JsonDocument.Parse(await bookingResponse.Content.ReadAsStringAsync());
        Assert.Equal("booking.resource_inactive", problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TenantMember_CanReadDashboardButCannotMutate()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, resourceId, token, _) = await ProvisionDashboardAdminAsync(adminClient, "Member");
        using var client = CreateDashboardClient(tenantId, token);

        using var sessionResponse = await client.GetAsync("/api/dashboard/session");
        using var resourcesResponse = await client.GetAsync("/api/dashboard/resources");
        using var createResourceResponse = await client.PostAsJsonAsync(
            "/api/dashboard/resources",
            new CreateResourceRequest("Denied Resource", ResourceType.Room));
        using var replaceAvailabilityResponse = await client.PutAsJsonAsync(
            $"/api/dashboard/resources/{resourceId}/availability",
            new ReplaceAvailabilityRequest([]));
        using var updateResourceResponse = await client.PutAsJsonAsync(
            $"/api/dashboard/resources/{resourceId}",
            new UpdateResourceRequest("Denied update", ResourceType.Room, 1, 0, true));
        using var cancelResponse = await client.PostAsJsonAsync(
            $"/api/dashboard/bookings/{Guid.NewGuid()}/cancel",
            new { reason = "Not permitted" });

        Assert.Equal(HttpStatusCode.OK, sessionResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, resourcesResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, createResourceResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, replaceAvailabilityResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, updateResourceResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, cancelResponse.StatusCode);
    }

    [Fact]
    public async Task DashboardResourceAndAvailability_AppearInResourcesAndPublicSlots()
    {
        using var adminClient = CreateAdminClient();
        var (tenantId, _, token, _) = await ProvisionDashboardAdminAsync(adminClient);
        using var client = CreateDashboardClient(tenantId, token);
        using var createResponse = await client.PostAsJsonAsync(
            "/api/dashboard/resources",
            new CreateResourceRequest("Dashboard Resource", ResourceType.Equipment));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var resource = await createResponse.Content.ReadFromJsonAsync<CreateResourceResponse>();
        Assert.NotNull(resource);

        var targetDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7));
        using var availabilityResponse = await client.PutAsJsonAsync(
            $"/api/dashboard/resources/{resource.ResourceId}/availability",
            new ReplaceAvailabilityRequest(
            [
                new AvailabilityWindowRequest(targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(17, 0))
            ]));
        Assert.Equal(HttpStatusCode.OK, availabilityResponse.StatusCode);

        using var listResponse = await client.GetAsync("/api/dashboard/resources");
        var resources = await listResponse.Content.ReadFromJsonAsync<DashboardResourceResponse[]>();
        Assert.NotNull(resources);
        var listedResource = Assert.Single(resources, candidate => candidate.ResourceId == resource.ResourceId);
        Assert.Single(listedResource.Availability);

        using var publicClient = factory.CreateClient();
        publicClient.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());
        using var slotsResponse = await publicClient.GetAsync(
            $"/api/availability/slots?resourceId={resource.ResourceId}&date={targetDate:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, slotsResponse.StatusCode);
        var slots = await slotsResponse.Content.ReadFromJsonAsync<GetAvailableSlotsResponse>();
        Assert.NotNull(slots);
        Assert.NotEmpty(slots.Slots);
    }

    private HttpClient CreateAdminClient()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);
        return client;
    }

    private HttpClient CreateDashboardClient(Guid tenantId, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString());
        return client;
    }

    private async Task<Guid> CreateStoredBookingAsync(Guid tenantId, Guid resourceId, DateTime startUtc)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var resource = await dbContext.Resources.IgnoreQueryFilters()
            .SingleAsync(candidate => candidate.Id == resourceId);
        var now = DateTime.UtcNow;
        var booking = Booking.Create(
            tenantId,
            resource,
            $"customer-{Guid.NewGuid():N}@example.com",
            Guid.NewGuid().ToString(),
            startUtc,
            startUtc.AddHours(1),
            now);

        dbContext.Bookings.Add(booking);
        await dbContext.SaveChangesAsync();
        return booking.Id;
    }

    private async Task<int> CountCancellationEventsAsync(Guid bookingId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloads = await dbContext.OutboxMessages.IgnoreQueryFilters()
            .Where(message => message.EventType == typeof(BookingCancelledEvent).FullName)
            .Select(message => message.Payload)
            .ToArrayAsync();

        return payloads.Count(payload => payload.Contains(bookingId.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string> GetCancellationEventPayloadAsync(Guid bookingId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloads = await dbContext.OutboxMessages.IgnoreQueryFilters()
            .Where(message => message.EventType == typeof(BookingCancelledEvent).FullName)
            .Select(message => message.Payload)
            .ToArrayAsync();

        return Assert.Single(payloads, payload =>
            payload.Contains(bookingId.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(Guid TenantId, Guid ResourceId, string Token, Guid UserId)> ProvisionDashboardAdminAsync(
        HttpClient client,
        string role = "Admin")
    {
        using var tenantResponse = await client.PostAsJsonAsync(
            "/admin/tenants",
            new CreateTenantRequest("Dashboard Test", $"dashboard-{Guid.NewGuid():N}", "UTC"));
        Assert.Equal(HttpStatusCode.Created, tenantResponse.StatusCode);
        var tenant = await tenantResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();
        Assert.NotNull(tenant);

        using var resourceResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources",
            new CreateResourceRequest("Dashboard Room", ResourceType.Room));
        Assert.Equal(HttpStatusCode.Created, resourceResponse.StatusCode);
        var resource = await resourceResponse.Content.ReadFromJsonAsync<CreateResourceResponse>();
        Assert.NotNull(resource);

        using var availabilityResponse = await client.PutAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/resources/{resource.ResourceId}/availability",
            new ReplaceAvailabilityRequest(Enum.GetValues<DayOfWeek>()
                .Select(day => new AvailabilityWindowRequest(day, new TimeOnly(9, 0), new TimeOnly(17, 0)))
                .ToArray()));
        Assert.Equal(HttpStatusCode.OK, availabilityResponse.StatusCode);

        using var memberResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/members",
            new UpsertMemberRequest(null, role));
        Assert.Equal(HttpStatusCode.Created, memberResponse.StatusCode);
        var member = await memberResponse.Content.ReadFromJsonAsync<UpsertMemberResponse>();
        Assert.NotNull(member);

        using var tokenResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenant.TenantId}/tokens",
            new IssueTokenRequest(member.UserId));
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var token = await tokenResponse.Content.ReadFromJsonAsync<IssueTokenResponse>();
        Assert.NotNull(token);

        return (tenant.TenantId, resource.ResourceId, token.AccessToken, member.UserId);
    }
}