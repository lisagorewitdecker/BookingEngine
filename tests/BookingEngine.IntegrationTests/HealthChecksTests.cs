using System.Net;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BookingEngine.IntegrationTests;

[Collection(BookingEngineTestCollection.Name)]
public sealed class HealthChecksTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task Health_WhenPostgresIsHealthyAndRedisIsNotConfigured_ReturnsHealthy()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Health_WhenRedisIsUnavailable_ReturnsDegradedAndRemainsReady()
    {
        await using var healthFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:redis", "127.0.0.1:1,abortConnect=false,connectTimeout=500,syncTimeout=500"));
        using var client = healthFactory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Degraded", await response.Content.ReadAsStringAsync());
    }
}