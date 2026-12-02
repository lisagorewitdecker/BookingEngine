using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace BookingEngine.IntegrationTests;

/// <summary>
/// Guards the rule that unsigned or expired tokens are only ever accepted in Development with
/// Auth:AllowUnsignedDevTokens=true. No database is needed: startup migrations are switched off and the
/// hub negotiate endpoint is authorized before anything touches PostgreSQL.
/// </summary>
public sealed class AuthenticationEnvironmentTests
{
    private const string NegotiateUrl = "/hubs/bookings/negotiate?negotiateVersion=1";
    private const string Issuer = "booking-engine-auth-tests";
    private const string Audience = "booking-engine-auth-test-client";
    private const string SigningSecret = "auth-environment-tests-signing-key-32-bytes!";
    private const string OtherSigningSecret = "a-different-signing-key-of-at-least-32-bytes";

    public static TheoryData<string> NonDevelopmentEnvironments => new() { "Production", "Staging" };

    [Theory]
    [MemberData(nameof(NonDevelopmentEnvironments))]
    public async Task Hub_OutsideDevelopment_RejectsAnonymousUnsignedAndExpiredTokens(string environment)
    {
        await using var factory = CreateFactory(environment, WithJwtSettings());
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, token: null));
        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, CreateUnsignedToken(expiresIn: TimeSpan.FromMinutes(5))));
        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, CreateSignedToken(expiresIn: TimeSpan.FromMinutes(-5))));
    }

    [Fact]
    public async Task Hub_OutsideDevelopment_LogsRejectedTokenAtInformation()
    {
        var logs = new AuthenticationLogCapture();
        await using var baseFactory = CreateFactory("Production", WithJwtSettings());
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            await NegotiateAsync(client, CreateUnsignedToken(expiresIn: TimeSpan.FromMinutes(5))));

        Assert.Contains(logs.Entries, entry =>
            entry.Level == LogLevel.Information &&
            entry.Category.StartsWith("Microsoft.AspNetCore.Authentication", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(NonDevelopmentEnvironments))]
    public async Task Hub_OutsideDevelopment_RejectsWrongKeyIssuerAndAudience(string environment)
    {
        await using var factory = CreateFactory(environment, WithJwtSettings());
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, CreateSignedToken(signingSecret: OtherSigningSecret)));
        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, CreateSignedToken(issuer: "someone-else")));
        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, CreateSignedToken(audience: "another-audience")));
    }

    [Theory]
    [MemberData(nameof(NonDevelopmentEnvironments))]
    public async Task Hub_OutsideDevelopment_AcceptsValidSignedToken(string environment)
    {
        await using var factory = CreateFactory(environment, WithJwtSettings());
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await NegotiateAsync(client, CreateSignedToken()));
    }

    [Fact]
    public async Task BookingApi_OutsideDevelopment_StaysAnonymous()
    {
        await using var factory = CreateFactory("Production", WithJwtSettings());
        using var client = factory.CreateClient();

        // The tenant header is what these endpoints require; a missing token must not turn into a 401
        using var slots = await client.GetAsync($"/api/availability/slots?resourceId={Guid.NewGuid()}&date=2026-12-07");
        using var booking = await client.PostAsync("/api/bookings", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, slots.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, booking.StatusCode);
    }

    [Theory]
    [MemberData(nameof(NonDevelopmentEnvironments))]
    public async Task Startup_OutsideDevelopment_WithAllowUnsignedDevTokens_Fails(string environment)
    {
        var settings = WithJwtSettings();
        settings["Auth:AllowUnsignedDevTokens"] = "true";
        await using var factory = CreateFactory(environment, settings);

        var exception = Assert.Throws<OptionsValidationException>(() => factory.Services);

        Assert.Contains("Auth:AllowUnsignedDevTokens cannot be enabled outside the Development environment", exception.Message);
    }

    [Theory]
    [InlineData("Production", "Jwt:SigningKey", null, "Jwt:SigningKey is required")]
    [InlineData("Staging", "Jwt:SigningKey", null, "Jwt:SigningKey is required")]
    [InlineData("Production", "Jwt:SigningKey", "too-short", "Jwt:SigningKey must be at least 32 bytes")]
    [InlineData("Production", "Jwt:Issuer", null, "Jwt:Issuer is required")]
    [InlineData("Production", "Jwt:Audience", null, "Jwt:Audience is required")]
    [InlineData("Development", "Jwt:SigningKey", null, "Jwt:SigningKey is required")]
    public async Task Startup_WithoutUnsignedOptIn_WithIncompleteJwtSettings_Fails(
        string environment,
        string key,
        string? value,
        string expectedMessage)
    {
        var settings = WithJwtSettings();
        if (value is null)
        {
            settings.Remove(key);
        }
        else
        {
            settings[key] = value;
        }

        await using var factory = CreateFactory(environment, settings);

        var exception = Assert.Throws<OptionsValidationException>(() => factory.Services);

        Assert.Contains(expectedMessage, exception.Message);
    }

    [Fact]
    public async Task Hub_InDevelopmentWithOptIn_AcceptsUnsignedAndExpiredTokens()
    {
        await using var factory = CreateFactory("Development", new Dictionary<string, string>
        {
            ["Auth:AllowUnsignedDevTokens"] = "true"
        });
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, token: null));
        Assert.Equal(HttpStatusCode.OK, await NegotiateAsync(client, CreateUnsignedToken(expiresIn: TimeSpan.FromMinutes(5))));
        Assert.Equal(HttpStatusCode.OK, await NegotiateAsync(client, CreateUnsignedToken(expiresIn: TimeSpan.FromHours(-1))));
    }

    [Fact]
    public async Task Hub_InDevelopmentWithoutOptIn_RejectsUnsignedAndExpiredTokens()
    {
        await using var factory = CreateFactory("Development", WithJwtSettings());
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, CreateUnsignedToken(expiresIn: TimeSpan.FromMinutes(5))));
        Assert.Equal(HttpStatusCode.Unauthorized, await NegotiateAsync(client, CreateSignedToken(expiresIn: TimeSpan.FromMinutes(-5))));
        Assert.Equal(HttpStatusCode.OK, await NegotiateAsync(client, CreateSignedToken()));
    }

    private static Dictionary<string, string> WithJwtSettings() => new()
    {
        ["Jwt:SigningKey"] = SigningSecret,
        ["Jwt:Issuer"] = Issuer,
        ["Jwt:Audience"] = Audience
    };

    private static WebApplicationFactory<Program> CreateFactory(string environment, Dictionary<string, string> settings)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting(
                "ConnectionStrings:bookingdb",
                "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused");

            // Set every auth setting explicitly so values from the machine's environment cannot leak in
            builder.UseSetting("Auth:AllowUnsignedDevTokens", settings.GetValueOrDefault("Auth:AllowUnsignedDevTokens", "false"));
            foreach (var key in new[] { "Jwt:SigningKey", "Jwt:Issuer", "Jwt:Audience" })
            {
                builder.UseSetting(key, settings.GetValueOrDefault(key, string.Empty));
            }
        });
    }

    private static async Task<HttpStatusCode> NegotiateAsync(HttpClient client, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, NegotiateUrl);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static string CreateSignedToken(
        TimeSpan? expiresIn = null,
        string signingSecret = SigningSecret,
        string issuer = Issuer,
        string audience = Audience)
    {
        var expires = DateTime.UtcNow.Add(expiresIn ?? TimeSpan.FromMinutes(5));
        var token = new JwtSecurityToken(
            issuer,
            audience,
            [
                new Claim("tenant_id", Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
            ],
            expires.AddMinutes(-10),
            expires,
            new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingSecret)),
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string CreateUnsignedToken(TimeSpan expiresIn)
    {
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "none", typ = "JWT" }));
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = "auth-environment-test",
            tenant_id = Guid.NewGuid(),
            iss = Issuer,
            aud = Audience,
            exp = DateTimeOffset.UtcNow.Add(expiresIn).ToUnixTimeSeconds()
        }));

        return $"{header}.{payload}.";
    }

    private static string Base64UrlEncode(byte[] value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private sealed class AuthenticationLogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(string categoryName, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue(new LogEntry(categoryName, logLevel, formatter(state, exception)));
            }
        }

        public sealed record LogEntry(string Category, LogLevel Level, string Message);
    }
}
