using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BookingEngine.IntegrationTests;

/// <summary>
/// The Kubernetes probes and the Dockerfile HEALTHCHECK call /health while the deployment runs as Production,
/// so the health endpoints must not be limited to Development. No database is needed: startup migrations are
/// switched off and only the built-in "self" check is registered.
/// </summary>
public sealed class HealthEndpointEnvironmentTests
{
    [Theory]
    [InlineData("Production", "/health")]
    [InlineData("Production", "/alive")]
    [InlineData("Staging", "/health")]
    [InlineData("Development", "/health")]
    public async Task HealthEndpoints_AreServedWithoutTenantOrToken(string environment, string path)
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

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }
}
