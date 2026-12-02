using System.Security.Claims;
using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace BookingEngine.UnitTests;

public sealed class TenantMembershipHandlerTests
{
    [Fact]
    public async Task HandleAsync_ActiveMemberWithMatchingTenantClaim_Succeeds()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var membershipService = CreateMembershipService(tenantId, userId, "Member");
        var handler = new TenantMembershipHandler(membershipService, new TenantContext());
        var requirement = new TenantMembershipRequirement();
        var authorizationContext = CreateContext(requirement, tenantId, userId, tenantId, "Member");

        await handler.HandleAsync(authorizationContext);

        Assert.True(authorizationContext.HasSucceeded);
    }

    [Fact]
    public async Task HandleAsync_WithoutActiveMembership_Fails()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var membershipService = CreateMembershipService(tenantId, userId, null);
        var handler = new TenantMembershipHandler(membershipService, new TenantContext());
        var authorizationContext = CreateContext(new TenantMembershipRequirement(), tenantId, userId, tenantId, "Member");

        await handler.HandleAsync(authorizationContext);

        Assert.False(authorizationContext.HasSucceeded);
    }

    [Fact]
    public async Task HandleAsync_TenantNotInClaims_FailsBeforeDatabaseLookup()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var claimedTenantId = Guid.NewGuid();
        var membershipService = Substitute.For<ITenantMembershipService>();
        membershipService.GetAuthorizedTenantsFromClaims(Arg.Any<ClaimsPrincipal>())
            .Returns(new HashSet<string> { claimedTenantId.ToString() });
        var handler = new TenantMembershipHandler(membershipService, new TenantContext());
        var authorizationContext = CreateContext(new TenantMembershipRequirement(), tenantId, userId, claimedTenantId, "Member");

        await handler.HandleAsync(authorizationContext);

        Assert.False(authorizationContext.HasSucceeded);
        await membershipService.DidNotReceive()
            .GetActiveMembershipRoleAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_NonGuidSubject_FailsBeforeDatabaseLookup()
    {
        var tenantId = Guid.NewGuid();
        var membershipService = Substitute.For<ITenantMembershipService>();
        membershipService.GetAuthorizedTenantsFromClaims(Arg.Any<ClaimsPrincipal>())
            .Returns(new HashSet<string> { tenantId.ToString() });
        var handler = new TenantMembershipHandler(membershipService, new TenantContext());
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "not-a-guid"),
            new Claim("tenant_id", tenantId.ToString())
        ], "test"));
        var authorizationContext = new AuthorizationHandlerContext(
            [new TenantMembershipRequirement()], principal, tenantId);

        await handler.HandleAsync(authorizationContext);

        Assert.False(authorizationContext.HasSucceeded);
        await membershipService.DidNotReceive()
            .GetActiveMembershipRoleAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_UsesMembershipRoleInsteadOfTokenRoleClaim()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var membershipService = CreateMembershipService(tenantId, userId, "Member");
        var handler = new TenantMembershipHandler(membershipService, new TenantContext());
        var requirement = new TenantMembershipRequirement(TenantRoles.Admin);
        var authorizationContext = CreateContext(requirement, tenantId, userId, tenantId, "Admin");

        await handler.HandleAsync(authorizationContext);
        Assert.False(authorizationContext.HasSucceeded);

        membershipService.GetActiveMembershipRoleAsync(tenantId, userId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(TenantRoles.Admin));
        authorizationContext = CreateContext(requirement, tenantId, userId, tenantId, "Member");

        await handler.HandleAsync(authorizationContext);
        Assert.True(authorizationContext.HasSucceeded);
    }

    [Fact]
    public async Task HandleAsync_HttpRequestNamingTheMemberTenant_Succeeds()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var membershipService = CreateMembershipService(tenantId, userId, "Member");
        var handler = new TenantMembershipHandler(membershipService, new TenantContext());
        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = tenantId.ToString();
        httpContext.Request.Headers[TenantResolutionMiddleware.TenantHeaderName] = tenantId.ToString();
        var authorizationContext = CreateContext(new TenantMembershipRequirement(), httpContext, userId, tenantId, "Member");

        await handler.HandleAsync(authorizationContext);

        Assert.True(authorizationContext.HasSucceeded);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("route")]
    [InlineData("query")]
    [InlineData("malformed-header")]
    [InlineData("resolved-context")]
    public async Task HandleAsync_HttpRequestNamingAnotherTenant_FailsBeforeDatabaseLookup(string source)
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var membershipService = CreateMembershipService(tenantId, userId, "Member");
        var tenantContext = new TenantContext();
        var httpContext = new DefaultHttpContext();
        switch (source)
        {
            case "header":
                httpContext.Request.Headers[TenantResolutionMiddleware.TenantHeaderName] = otherTenantId.ToString();
                break;
            case "route":
                httpContext.Request.RouteValues["tenantId"] = otherTenantId.ToString();
                break;
            case "query":
                httpContext.Request.QueryString = new QueryString($"?tenantId={otherTenantId}");
                break;
            case "malformed-header":
                httpContext.Request.Headers[TenantResolutionMiddleware.TenantHeaderName] = "not-a-guid";
                break;
            default:
                tenantContext.SetTenant(otherTenantId, "UTC");
                break;
        }

        var handler = new TenantMembershipHandler(membershipService, tenantContext);
        var authorizationContext = CreateContext(new TenantMembershipRequirement(), httpContext, userId, tenantId, "Member");

        await handler.HandleAsync(authorizationContext);

        Assert.False(authorizationContext.HasSucceeded);
        await membershipService.DidNotReceive()
            .GetActiveMembershipRoleAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static ITenantMembershipService CreateMembershipService(Guid tenantId, Guid userId, string? role)
    {
        var membershipService = Substitute.For<ITenantMembershipService>();
        membershipService.GetAuthorizedTenantsFromClaims(Arg.Any<ClaimsPrincipal>())
            .Returns(new HashSet<string> { tenantId.ToString() });
        membershipService.GetActiveMembershipRoleAsync(tenantId, userId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(role));
        return membershipService;
    }

    private static AuthorizationHandlerContext CreateContext(
        TenantMembershipRequirement requirement,
        object resource,
        Guid userId,
        Guid claimedTenantId,
        string tokenRole)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", userId.ToString()),
            new Claim("tenant_id", claimedTenantId.ToString()),
            new Claim("role", tokenRole)
        ], "test"));
        return new AuthorizationHandlerContext([requirement], principal, resource);
    }
}