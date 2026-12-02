using System.Net;
using System.Net.Http.Json;
using BookingEngine.Api.Common.Domain;
using Microsoft.AspNetCore.Hosting;
using BookingEngine.Api.Features.Admin.Availability;
using BookingEngine.Api.Features.Admin.Members;
using BookingEngine.Api.Features.Admin.Resources;
using BookingEngine.Api.Features.Admin.Tenants;
using BookingEngine.Api.Features.Admin.Tokens;
using BookingEngine.Api.Common.Authorization;
using BookingEngine.IntegrationTests.Infrastructure;

namespace BookingEngine.IntegrationTests;

[Collection(BookingEngineTestCollection.Name)]
public sealed class AdminApiTests(BookingEngineWebAppFactory factory)
{
    private const string AdminKey = "integration-tests-admin-key-with-at-least-32-bytes";

    [Fact]
    public async Task PostTenant_WithoutAdminKey_ReturnsUnauthorized()
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/admin/tenants", new
        {
            name = "Provisioning Test",
            slug = $"provisioning-{Guid.NewGuid():N}",
            ianaTimezone = "UTC"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AdminEndpoints_InvalidKey_ReturnUnauthorizedBeforeUnknownTenantLookup()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Admin-Key", "incorrect-admin-key");

        using var response = await client.PostAsJsonAsync(
            $"/admin/tenants/{Guid.NewGuid()}/resources",
            new CreateResourceRequest("Room", BookingEngine.Api.Common.Domain.ResourceType.Room));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void CreateClient_WithConfiguredShortAdminKey_FailsApiStartup()
    {
        using var invalidFactory = factory.WithWebHostBuilder(builder => builder.UseSetting("Admin:ApiKey", "short-key"));

        var exception = Record.Exception(() => invalidFactory.CreateClient());

        Assert.NotNull(exception);
        Assert.Contains("Admin:ApiKey", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateTenant_ValidRequest_ReturnsCreatedAndListsTenant()
    {
        using var client = CreateAdminClient();
        var request = new CreateTenantRequest(" Provisioned Tenant ", $"provisioned-{Guid.NewGuid():N}", "UTC");

        using var createResponse = await client.PostAsJsonAsync("/admin/tenants", request);

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();
        Assert.NotNull(created);
        Assert.Equal("Provisioned Tenant", created.Name);
        Assert.Equal(request.Slug, created.Slug);

        using var listResponse = await client.GetAsync("/admin/tenants");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var tenants = await listResponse.Content.ReadFromJsonAsync<List<TenantSummaryResponse>>();
        Assert.NotNull(tenants);
        Assert.Contains(tenants, tenant => tenant.TenantId == created.TenantId);
    }

    [Fact]
    public async Task CreateTenant_DuplicateSlug_ReturnsConflict()
    {
        using var client = CreateAdminClient();
        var request = new CreateTenantRequest("Duplicate Tenant", $"duplicate-{Guid.NewGuid():N}", "UTC");

        using var firstResponse = await client.PostAsJsonAsync("/admin/tenants", request);
        using var duplicateResponse = await client.PostAsJsonAsync("/admin/tenants", request);

        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);
    }

    [Theory]
    [InlineData("bad slug", "UTC")]
    [InlineData("valid-slug", "Not/A-Timezone")]
    public async Task CreateTenant_InvalidRequest_ReturnsBadRequest(string slug, string timezone)
    {
        using var client = CreateAdminClient();

        using var response = await client.PostAsJsonAsync(
            "/admin/tenants",
            new CreateTenantRequest("Tenant", slug, timezone));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateResource_UnknownTenant_ReturnsNotFound()
    {
        using var client = CreateAdminClient();

        using var response = await client.PostAsJsonAsync(
            $"/admin/tenants/{Guid.NewGuid()}/resources",
            new CreateResourceRequest("Room", BookingEngine.Api.Common.Domain.ResourceType.Room));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ReplaceAvailability_ResourceFromAnotherTenant_ReturnsNotFound()
    {
        using var client = CreateAdminClient();
        var firstTenantId = await CreateTenantAsync(client, $"first-{Guid.NewGuid():N}");
        var secondTenantId = await CreateTenantAsync(client, $"second-{Guid.NewGuid():N}");
        using var resourceResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{firstTenantId}/resources",
            new CreateResourceRequest("Room", ResourceType.Room));
        Assert.Equal(HttpStatusCode.Created, resourceResponse.StatusCode);
        var resource = await resourceResponse.Content.ReadFromJsonAsync<CreateResourceResponse>();
        Assert.NotNull(resource);

        using var availabilityResponse = await client.PutAsJsonAsync(
            $"/admin/tenants/{secondTenantId}/resources/{resource.ResourceId}/availability",
            new ReplaceAvailabilityRequest(
            [
                new AvailabilityWindowRequest(DayOfWeek.Monday, new TimeOnly(9, 0), new TimeOnly(17, 0))
            ]));

        Assert.Equal(HttpStatusCode.NotFound, availabilityResponse.StatusCode);
    }

    [Fact]
    public async Task UpsertMember_CreatesAndThenUpdatesExistingMembership()
    {
        using var client = CreateAdminClient();
        var tenantId = await CreateTenantAsync(client, $"member-{Guid.NewGuid():N}");

        using var createResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenantId}/members",
            new UpsertMemberRequest(null, TenantRoles.Member));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<UpsertMemberResponse>();
        Assert.NotNull(created);
        Assert.NotEqual(Guid.Empty, created.UserId);

        using var updateResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenantId}/members",
            new UpsertMemberRequest(created.UserId, TenantRoles.Admin, IsActive: false));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<UpsertMemberResponse>();
        Assert.NotNull(updated);
        Assert.Equal(TenantRoles.Admin, updated.Role);
        Assert.False(updated.IsActive);
    }

    [Fact]
    public async Task IssueToken_RequiresActiveMembershipAndValidLifetime()
    {
        using var client = CreateAdminClient();
        var tenantId = await CreateTenantAsync(client, $"token-{Guid.NewGuid():N}");
        var otherTenantId = await CreateTenantAsync(client, $"other-token-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        var tokenPath = $"/admin/tenants/{tenantId}/tokens";

        using var missingMemberResponse = await client.PostAsJsonAsync(tokenPath, new IssueTokenRequest(userId));
        Assert.Equal(HttpStatusCode.NotFound, missingMemberResponse.StatusCode);

        using var otherTenantMemberResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{otherTenantId}/members",
            new UpsertMemberRequest(userId, TenantRoles.Member));
        Assert.Equal(HttpStatusCode.Created, otherTenantMemberResponse.StatusCode);
        using var otherTenantTokenResponse = await client.PostAsJsonAsync(tokenPath, new IssueTokenRequest(userId));
        Assert.Equal(HttpStatusCode.NotFound, otherTenantTokenResponse.StatusCode);

        using var inactiveMemberResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenantId}/members",
            new UpsertMemberRequest(userId, TenantRoles.Member, IsActive: false));
        Assert.Equal(HttpStatusCode.Created, inactiveMemberResponse.StatusCode);
        using var inactiveTokenResponse = await client.PostAsJsonAsync(tokenPath, new IssueTokenRequest(userId));
        Assert.Equal(HttpStatusCode.NotFound, inactiveTokenResponse.StatusCode);

        using var activateResponse = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenantId}/members",
            new UpsertMemberRequest(userId, TenantRoles.Admin));
        Assert.Equal(HttpStatusCode.OK, activateResponse.StatusCode);

        foreach (var lifetimeMinutes in new[] { 0, 1441 })
        {
            using var invalidLifetimeResponse = await client.PostAsJsonAsync(
                tokenPath,
                new IssueTokenRequest(userId, lifetimeMinutes));
            Assert.Equal(HttpStatusCode.BadRequest, invalidLifetimeResponse.StatusCode);
        }

        var tokenRequestedAtUtc = DateTime.UtcNow;
        using var tokenResponse = await client.PostAsJsonAsync(tokenPath, new IssueTokenRequest(userId));
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var token = await tokenResponse.Content.ReadFromJsonAsync<IssueTokenResponse>();
        Assert.NotNull(token);
        Assert.Equal("Bearer", token.TokenType);
        Assert.Equal(TenantRoles.Admin, token.Role);
        Assert.Equal(userId, token.UserId);
        Assert.Equal(tenantId, token.TenantId);
        Assert.False(string.IsNullOrWhiteSpace(token.AccessToken));
        Assert.InRange(token.ExpiresAtUtc, tokenRequestedAtUtc.AddMinutes(59), DateTime.UtcNow.AddMinutes(61));
    }

    [Fact]
    public async Task UpsertMember_RejectsUnknownRole()
    {
        using var client = CreateAdminClient();
        var tenantId = await CreateTenantAsync(client, $"invalid-role-{Guid.NewGuid():N}");

        using var response = await client.PostAsJsonAsync(
            $"/admin/tenants/{tenantId}/members",
            new UpsertMemberRequest(null, "Owner"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<Guid> CreateTenantAsync(HttpClient client, string slug)
    {
        using var response = await client.PostAsJsonAsync(
            "/admin/tenants",
            new CreateTenantRequest("Provisioned Tenant", slug, "UTC"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var tenant = await response.Content.ReadFromJsonAsync<CreateTenantResponse>();
        Assert.NotNull(tenant);
        return tenant.TenantId;
    }

    private HttpClient CreateAdminClient()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);
        return client;
    }
}