using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BookingEngine.IntegrationTests;

/// <summary>
/// Health endpoints are available in every environment. With an unreachable database, readiness fails while
/// liveness remains healthy; startup migrations are disabled so no database is needed to test the endpoints.
/// </summary>
public sealed class HealthEndpointEnvironmentTests
{
    [Theory]
    [InlineData("Production", "/health", 503, "Unhealthy")]
    [InlineData("Production", "/alive", 200, "Healthy")]
    [InlineData("Staging", "/health", 503, "Unhealthy")]
    [InlineData("Staging", "/alive", 200, "Healthy")]
    [InlineData("Development", "/health", 503, "Unhealthy")]
    [InlineData("Development", "/alive", 200, "Healthy")]
    public async Task HealthEndpoints_AreServedWithoutTenantOrToken(
        string environment,
        string path,
        int expectedStatusCode,
        string expectedHealthStatus)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting(
                "ConnectionStrings:bookingdb",
                "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("Auth:AllowUnsignedDevTokens", "false");
            builder.UseSetting("Jwt:SigningKey", "health-endpoint-tests-signing-key-32-bytes!!");
            builder.UseSetting("Jwt:Issuer", "booking-engine-health-tests");
            builder.UseSetting("Jwt:Audience", "booking-engine-health-test-client");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(expectedStatusCode, (int)response.StatusCode);
        Assert.Equal(expectedHealthStatus, await response.Content.ReadAsStringAsync());
    }
}
