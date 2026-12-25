using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

        var certificateBase64 = CreateDataProtectionCertificate();
        await using var firstApi = CreateApiFactory(redis.GetConnectionString(), certificateBase64);
        await using var secondApi = CreateApiFactory(redis.GetConnectionString(), certificateBase64);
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
        var keyXml = string.Join(Environment.NewLine, keys.Select(key => key.ToString()));

        Assert.NotEmpty(keys);
        Assert.Contains("<EncryptedData", keyXml, StringComparison.Ordinal);
        Assert.DoesNotContain("<masterKey", keyXml, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(payload, secondProtector.Unprotect(protectedPayload));
    }

    [Fact]
    public void ApiWithInvalidDataProtectionCertificate_FailsAtStartup()
    {
        using var api = CreateApiFactory(redisConnectionString: null, certificateBase64: "not-base64");

        var exception = Assert.Throws<InvalidOperationException>(() => api.CreateClient());

        Assert.Contains("DataProtection:CertificateBase64", exception.ToString(), StringComparison.Ordinal);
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

    private WebApplicationFactory<Program> CreateApiFactory(
        string? redisConnectionString,
        string? certificateBase64 = null)
    {
        return factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:redis", redisConnectionString ?? string.Empty);
            if (certificateBase64 is not null)
            {
                builder.UseSetting("DataProtection:CertificateBase64", certificateBase64);
            }
        });
    }

    private static string CreateDataProtectionCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=BookingEngine Data Protection Tests",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddDays(1));

        return Convert.ToBase64String(certificate.Export(X509ContentType.Pfx));
    }
}