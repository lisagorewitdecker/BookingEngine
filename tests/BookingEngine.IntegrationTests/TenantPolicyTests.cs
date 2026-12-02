using System.Security.Claims;
using System.Text.Encodings.Web;
using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BookingEngine.IntegrationTests;

public sealed class TenantPolicyTests
{
    [Fact]
    public async Task TenantPolicies_UseActiveMembershipRoleAndSingleTenantClaim()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var memberships = new ProbeMembershipService();
        memberships.SetRole(tenantId, userId, "Member");
        await using var app = await CreateProbeApplicationAsync(memberships);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Tenant-Id", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Token-Role", "Admin");

        using var memberResponse = await client.GetAsync("/tenant/member");
        using var memberOnAdminPolicyResponse = await client.GetAsync("/tenant/admin");
        Assert.Equal(System.Net.HttpStatusCode.OK, memberResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, memberOnAdminPolicyResponse.StatusCode);

        memberships.SetRole(tenantId, userId, "Admin");
        using var promotedResponse = await client.GetAsync("/tenant/admin");
        Assert.Equal(System.Net.HttpStatusCode.OK, promotedResponse.StatusCode);

        memberships.SetRole(tenantId, userId, "Member");
        using var demotedResponse = await client.GetAsync("/tenant/admin");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, demotedResponse.StatusCode);
    }

    [Fact]
    public async Task TenantMemberPolicy_AuthorizesTheTenantNamedByTheTenantHeader()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var memberships = new ProbeMembershipService();
        memberships.SetRole(tenantId, userId, "Member");
        await using var app = await CreateProbeApplicationAsync(memberships);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Tenant-Id", tenantId.ToString());

        using var ownTenantResponse = await SendAsync(client, "/tenant/member", tenantId.ToString());
        using var otherTenantResponse = await SendAsync(client, "/tenant/member", otherTenantId.ToString());
        using var malformedTenantResponse = await SendAsync(client, "/tenant/member", "not-a-guid");
        using var otherTenantQueryResponse = await client.GetAsync($"/tenant/member?tenantId={otherTenantId}");

        Assert.Equal(System.Net.HttpStatusCode.OK, ownTenantResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, otherTenantResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, malformedTenantResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, otherTenantQueryResponse.StatusCode);
    }

    [Fact]
    public async Task TenantMemberPolicy_AuthorizesTheTenantNamedByTheRoute()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var memberships = new ProbeMembershipService();
        memberships.SetRole(tenantId, userId, "Member");
        await using var app = await CreateProbeApplicationAsync(memberships);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Tenant-Id", tenantId.ToString());

        using var ownTenantResponse = await client.GetAsync($"/tenants/{tenantId}/member");
        using var otherTenantResponse = await client.GetAsync($"/tenants/{otherTenantId}/member");
        using var conflictingHeaderResponse = await SendAsync(
            client, $"/tenants/{tenantId}/member", otherTenantId.ToString());

        Assert.Equal(System.Net.HttpStatusCode.OK, ownTenantResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, otherTenantResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, conflictingHeaderResponse.StatusCode);
    }

    [Fact]
    public async Task TenantMemberPolicy_WithSeveralTenantClaims_RequiresTheRequestToNameTheTenant()
    {
        var firstTenantId = Guid.NewGuid();
        var secondTenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var memberships = new ProbeMembershipService();
        memberships.SetRole(firstTenantId, userId, "Member");
        await using var app = await CreateProbeApplicationAsync(memberships);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Tenant-Id", $"{firstTenantId},{secondTenantId}");

        using var unnamedTenantResponse = await client.GetAsync("/tenant/member");
        using var memberTenantResponse = await SendAsync(client, "/tenant/member", firstTenantId.ToString());
        using var claimedOnlyTenantResponse = await SendAsync(client, "/tenant/member", secondTenantId.ToString());

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, unnamedTenantResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, memberTenantResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, claimedOnlyTenantResponse.StatusCode);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string tenantHeader)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation(TenantResolutionMiddleware.TenantHeaderName, tenantHeader);
        return client.SendAsync(request);
    }

    private static async Task<WebApplication> CreateProbeApplicationAsync(ProbeMembershipService memberships)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddAuthentication("tenant-policy-test")
            .AddScheme<AuthenticationSchemeOptions, TenantPolicyAuthenticationHandler>("tenant-policy-test", _ => { });
        builder.Services.AddTenantAuthorization();
        builder.Services.AddSingleton<ITenantContext, TenantContext>();
        builder.Services.AddSingleton<ITenantMembershipService>(memberships);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/tenant/member", () => Results.Ok())
            .RequireAuthorization(AuthorizationPolicies.TenantMember);
        app.MapGet("/tenant/admin", () => Results.Ok())
            .RequireAuthorization(AuthorizationPolicies.TenantAdmin);
        app.MapGet("/tenants/{tenantId:guid}/member", () => Results.Ok())
            .RequireAuthorization(AuthorizationPolicies.TenantMember);
        await app.StartAsync();
        return app;
    }

    private sealed class TenantPolicyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var userId = Request.Headers["X-Test-User-Id"].ToString();
            var tenantId = Request.Headers["X-Test-Tenant-Id"].ToString();
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(tenantId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = tenantId
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => new Claim("tenant_id", value))
                .Append(new Claim("sub", userId))
                .Append(new Claim("role", Request.Headers["X-Test-Token-Role"].ToString()));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            var ticket = new AuthenticationTicket(principal, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private sealed class ProbeMembershipService : ITenantMembershipService
    {
        private readonly Dictionary<(Guid TenantId, Guid UserId), string> _roles = [];

        public void SetRole(Guid tenantId, Guid userId, string role) => _roles[(tenantId, userId)] = role;

        public HashSet<string> GetAuthorizedTenantsFromClaims(ClaimsPrincipal? user) =>
            user?.Claims
                .Where(claim => claim.Type == "tenant_id")
                .Select(claim => claim.Value)
                .ToHashSet(StringComparer.Ordinal) ?? [];

        public Task<bool> IsUserMemberOfTenantAsync(
            Guid tenantId,
            string userId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.TryParse(userId, out var userGuid) && _roles.ContainsKey((tenantId, userGuid)));

        public Task<string?> GetActiveMembershipRoleAsync(
            Guid tenantId,
            Guid userId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_roles.TryGetValue((tenantId, userId), out var role) ? role : null);

        public bool IsUserMemberOfTenantByClaimsOnly(ClaimsPrincipal? user, string tenantId) =>
            GetAuthorizedTenantsFromClaims(user).Contains(tenantId);
    }
}