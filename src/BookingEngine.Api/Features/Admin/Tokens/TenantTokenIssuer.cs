using System.Text;
using BookingEngine.Api.Common.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BookingEngine.Api.Features.Admin.Tokens;

public sealed record IssuedToken(string AccessToken, DateTime ExpiresAtUtc);

public sealed class TenantTokenIssuer(
    IOptions<JwtAuthenticationOptions> options,
    TimeProvider timeProvider)
{
    private readonly JwtAuthenticationOptions _options = options.Value;

    public bool CanIssueTokens =>
        !string.IsNullOrWhiteSpace(_options.SigningKey) &&
        Encoding.UTF8.GetByteCount(_options.SigningKey) >= JwtAuthenticationOptions.MinimumSigningKeyBytes;

    public IssuedToken Issue(Guid userId, Guid tenantId, string role, TimeSpan lifetime)
    {
        if (!CanIssueTokens)
        {
            throw new InvalidOperationException("JWT signing is not configured.");
        }

        var issuedAtUtc = timeProvider.GetUtcNow();
        var expiresAtUtc = issuedAtUtc.Add(lifetime);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            IssuedAt = issuedAtUtc.UtcDateTime,
            NotBefore = issuedAtUtc.UtcDateTime,
            Expires = expiresAtUtc.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = userId.ToString(),
                ["tenant_id"] = tenantId.ToString(),
                ["role"] = role,
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N")
            },
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey!)),
                SecurityAlgorithms.HmacSha256)
        };

        return new IssuedToken(new JsonWebTokenHandler().CreateToken(descriptor), expiresAtUtc.UtcDateTime);
    }
}