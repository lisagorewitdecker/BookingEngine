using System.Net;
using BookingEngine.Api.Common.DataProtection;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace BookingEngine.IntegrationTests;

[Collection("Outbox worker recovery")]
public sealed class DataProtectionKeyRingTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task ApiHostsSharingRedis_CanUnprotectEachOthersPayload()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        await using var redis = new RedisBuilder("redis:7-alpine").Build();
        await redis.StartAsync(cts.Token);

        await using var firstApi = CreateApiFactory(redis.GetConnectionString());
        await using var secondApi = CreateApiFactory(redis.GetConnectionString());
        using var firstClient = firstApi.CreateClient();
        using var secondClient = secondApi.CreateClient();
        using var firstResponse = await firstClient.GetAsync("/health", cts.Token);
        using var secondResponse = await secondClient.GetAsync("/health", cts.Token);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);

        var firstProtector = firstApi.Services
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(nameof(DataProtectionKeyRingTests));
        var secondProtector = secondApi.Services
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(nameof(DataProtectionKeyRingTests));
        const string payload = "shared data protection payload";
        var protectedPayload = firstProtector.Protect(payload);

        using var redisConnection = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        var keys = await redisConnection.GetDatabase()
            .ListRangeAsync(DataProtectionExtensions.KeyRingRedisKey);

        Assert.NotEmpty(keys);
        Assert.Equal(payload, secondProtector.Unprotect(protectedPayload));
    }

    [Fact]
    public async Task ApiWithoutRedisConnection_CanStartAndProtectPayload()
    {
        await using var api = CreateApiFactory(redisConnectionString: null);
        using var client = api.CreateClient();
        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var protector = api.Services
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(nameof(DataProtectionKeyRingTests));
        const string payload = "local data protection payload";

        Assert.Equal(payload, protector.Unprotect(protector.Protect(payload)));
    }

    private WebApplicationFactory<Program> CreateApiFactory(string? redisConnectionString)
    {
        return factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:redis", redisConnectionString ?? string.Empty);
        });
    }
}