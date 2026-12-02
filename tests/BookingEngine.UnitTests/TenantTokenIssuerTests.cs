using System.Text;
using BookingEngine.Api.Common.Authentication;
using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Features.Admin.Tokens;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BookingEngine.UnitTests;

public sealed class TenantTokenIssuerTests
{
    private const string SigningKey = "tenant-token-issuer-tests-signing-key-with-32-bytes";
    private const string Issuer = "booking-engine-tests";
    private const string Audience = "booking-engine-test-client";

    [Fact]
    public async Task Issue_CreatesStrictlyValidTokenWithExpectedClaimsAndLifetime()
    {
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var timeProvider = new FakeTimeProvider(now);
        var issuer = CreateIssuer(timeProvider);

        var issued = issuer.Issue(userId, tenantId, TenantRoles.Admin, TimeSpan.FromMinutes(90));
        var handler = new JsonWebTokenHandler();
        var validation = await handler.ValidateTokenAsync(issued.AccessToken, new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.Zero
        });

        Assert.True(validation.IsValid, validation.Exception?.Message);
        Assert.Equal(userId.ToString(), validation.Claims[JwtRegisteredClaimNames.Sub]);
        Assert.Equal(tenantId.ToString(), validation.Claims["tenant_id"]);
        Assert.Equal(TenantRoles.Admin, validation.Claims["role"]);
        Assert.False(string.IsNullOrWhiteSpace(validation.Claims[JwtRegisteredClaimNames.Jti]?.ToString()));
        Assert.Equal(now.AddMinutes(90).UtcDateTime, issued.ExpiresAtUtc);
    }

    [Fact]
    public void Issue_WhenSigningKeyIsMissing_IsUnavailable()
    {
        var issuer = new TenantTokenIssuer(
            Options.Create(new JwtAuthenticationOptions { Issuer = Issuer, Audience = Audience }),
            TimeProvider.System);

        Assert.False(issuer.CanIssueTokens);
        Assert.Throws<InvalidOperationException>(() => issuer.Issue(
            Guid.NewGuid(), Guid.NewGuid(), TenantRoles.Member, TimeSpan.FromMinutes(60)));
    }

    private static TenantTokenIssuer CreateIssuer(TimeProvider timeProvider) => new(
        Options.Create(new JwtAuthenticationOptions
        {
            SigningKey = SigningKey,
            Issuer = Issuer,
            Audience = Audience
        }),
        timeProvider);
}