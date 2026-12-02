using System.Text;
using BookingEngine.Api.Common.Authentication;
using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BookingEngine.IntegrationTests.Infrastructure;

public static class TestIdentity
{
    public static async Task SeedMembershipAsync(
        IServiceProvider services,
        Guid tenantId,
        Guid userId,
        string role = TenantRoles.Member,
        bool isActive = true,
        CancellationToken cancellationToken = default)
    {
        using var scope = services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var membership = await dbContext.TenantMemberships
            .Where(candidate => candidate.TenantId == tenantId && candidate.UserId == userId)
            .SingleOrDefaultAsync(cancellationToken);

        if (membership is null)
        {
            membership = new TenantMembership
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = userId,
                CreatedAtUtc = DateTime.UtcNow
            };
            dbContext.TenantMemberships.Add(membership);
        }

        membership.Role = role;
        membership.IsActive = isActive;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public static string CreateAccessToken(
        Guid userId,
        Guid tenantId,
        string role = TenantRoles.Member,
        TimeSpan? lifetime = null,
        TimeProvider? timeProvider = null,
        SymmetricSecurityKey? signingKey = null)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = BookingEngineWebAppFactory.JwtIssuer,
            Audience = BookingEngineWebAppFactory.JwtAudience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.Add(lifetime ?? TimeSpan.FromMinutes(60)).UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = userId.ToString(),
                ["tenant_id"] = tenantId.ToString(),
                ["role"] = role,
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N")
            },
            SigningCredentials = new SigningCredentials(
                signingKey ?? new SymmetricSecurityKey(Encoding.UTF8.GetBytes(BookingEngineWebAppFactory.JwtSigningSecret)),
                SecurityAlgorithms.HmacSha256)
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}