using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BookingEngine.Api.Common.Authentication;

public sealed class JwtAuthenticationOptions
{
    public const string AllowUnsignedDevTokensKey = "Auth:AllowUnsignedDevTokens";
    public const string JwtSectionName = "Jwt";
    public const int MinimumSigningKeyBytes = 32;

    /// <summary>
    /// Development-only opt-in that accepts unsigned, non-expiring tokens. Never honoured outside Development.
    /// </summary>
    public bool AllowUnsignedDevTokens { get; set; }

    public string? SigningKey { get; set; }
    public string? Issuer { get; set; }
    public string? Audience { get; set; }
}

public sealed class JwtAuthenticationOptionsValidator(IHostEnvironment environment)
    : IValidateOptions<JwtAuthenticationOptions>
{
    public ValidateOptionsResult Validate(string? name, JwtAuthenticationOptions options)
    {
        if (options.AllowUnsignedDevTokens)
        {
            return environment.IsDevelopment()
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(
                    $"{JwtAuthenticationOptions.AllowUnsignedDevTokensKey} cannot be enabled outside the Development " +
                    $"environment (current environment: {environment.EnvironmentName}).");
        }

        var failures = new List<string>();
        var requirement = environment.IsDevelopment()
            ? $"unless {JwtAuthenticationOptions.AllowUnsignedDevTokensKey} is enabled in Development"
            : "outside Development";

        if (string.IsNullOrWhiteSpace(options.SigningKey))
        {
            failures.Add($"Jwt:SigningKey is required {requirement}.");
        }
        else if (Encoding.UTF8.GetByteCount(options.SigningKey) < JwtAuthenticationOptions.MinimumSigningKeyBytes)
        {
            failures.Add($"Jwt:SigningKey must be at least {JwtAuthenticationOptions.MinimumSigningKeyBytes} bytes long.");
        }

        if (string.IsNullOrWhiteSpace(options.Issuer))
        {
            failures.Add($"Jwt:Issuer is required {requirement}.");
        }

        if (string.IsNullOrWhiteSpace(options.Audience))
        {
            failures.Add($"Jwt:Audience is required {requirement}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public static class JwtAuthenticationExtensions
{
    public static IServiceCollection AddBookingEngineAuthentication(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<JwtAuthenticationOptions>, JwtAuthenticationOptionsValidator>();
        services.AddOptions<JwtAuthenticationOptions>()
            .Configure<IConfiguration>((options, configuration) =>
            {
                configuration.GetSection(JwtAuthenticationOptions.JwtSectionName).Bind(options);
                options.AllowUnsignedDevTokens =
                    configuration.GetValue<bool>(JwtAuthenticationOptions.AllowUnsignedDevTokensKey);
            })
            .ValidateOnStart();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        // For SignalR WebSocket connections, browsers cannot set custom Authorization headers,
                        // so we read the token from the query string instead
                        var accessToken = context.Request.Query["access_token"];
                        var path = context.HttpContext.Request.Path;

                        if (!string.IsNullOrEmpty(accessToken) &&
                            path.StartsWithSegments("/hubs/bookings"))
                        {
                            context.Token = accessToken;
                        }

                        return Task.CompletedTask;
                    }
                };
            });

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtAuthenticationOptions>, IHostEnvironment>((options, authOptions, environment) =>
            {
                // Reading .Value runs the validator, so an invalid configuration can never produce a usable scheme
                var settings = authOptions.Value;

                options.TokenValidationParameters = settings.AllowUnsignedDevTokens && environment.IsDevelopment()
                    ? CreateUnsignedDevelopmentParameters()
                    : CreateStrictParameters(settings);
            });

        return services;
    }

    private static TokenValidationParameters CreateUnsignedDevelopmentParameters() => new()
    {
        RequireSignedTokens = false,
        ValidateIssuerSigningKey = false,
        ValidateIssuer = false,
        ValidateAudience = false,
        ValidateLifetime = false,
        SignatureValidator = (token, _) => new JsonWebToken(token)
    };

    private static TokenValidationParameters CreateStrictParameters(JwtAuthenticationOptions settings) => new()
    {
        RequireSignedTokens = true,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.SigningKey!)),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ValidateIssuer = true,
        ValidIssuer = settings.Issuer,
        ValidateAudience = true,
        ValidAudience = settings.Audience,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = TimeSpan.FromSeconds(30)
    };
}
