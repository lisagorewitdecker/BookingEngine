using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.StackExchangeRedis;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace BookingEngine.Api.Common.DataProtection;

public static class DataProtectionExtensions
{
    public const string KeyRingRedisKey = "BookingEngine:DataProtection-Keys";

    public static IServiceCollection AddBookingEngineDataProtection(
        this IServiceCollection services,
        IConfiguration configuration,
        string? redisConnectionString)
    {
        var certificate = LoadCertificate(configuration);
        var dataProtection = services.AddDataProtection()
            .SetApplicationName("BookingEngine");

        if (certificate is not null)
        {
            dataProtection
                .ProtectKeysWithCertificate(certificate)
                .UnprotectKeysWithAnyCertificate(certificate);
        }

        if (string.IsNullOrWhiteSpace(redisConnectionString))
        {
            return services;
        }

        var redisConfiguration = ConfigurationOptions.Parse(redisConnectionString);
        redisConfiguration.AbortOnConnectFail = false;

        services.AddSingleton<IConnectionMultiplexer>(
            _ => ConnectionMultiplexer.Connect(redisConfiguration));
        services.AddSingleton<Lazy<IConnectionMultiplexer>>(serviceProvider =>
            new Lazy<IConnectionMultiplexer>(
                () => serviceProvider.GetRequiredService<IConnectionMultiplexer>()));
        services.AddOptions<KeyManagementOptions>()
            .Configure<Lazy<IConnectionMultiplexer>>((options, redisConnection) =>
            {
                options.XmlRepository = new RedisXmlRepository(
                    () => redisConnection.Value.GetDatabase(),
                    KeyRingRedisKey);
            });

        return services;
    }

    private static X509Certificate2? LoadCertificate(IConfiguration configuration)
    {
        var certificateBase64 = configuration["DataProtection:CertificateBase64"];
        if (string.IsNullOrWhiteSpace(certificateBase64))
        {
            return null;
        }

        byte[] certificateBytes;
        try
        {
            certificateBytes = Convert.FromBase64String(certificateBase64);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "DataProtection:CertificateBase64 must be a base64-encoded PKCS#12 certificate.",
                exception);
        }

        var keyStorageFlags = OperatingSystem.IsMacOS()
            ? X509KeyStorageFlags.DefaultKeySet
            : X509KeyStorageFlags.EphemeralKeySet;

        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadPkcs12(
                certificateBytes,
                configuration["DataProtection:CertificatePassword"],
                keyStorageFlags);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException(
                "DataProtection:CertificateBase64 must contain a valid PKCS#12 certificate and private key.",
                exception);
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException(
                "DataProtection:CertificateBase64 must contain a private key for encrypting the Data Protection key ring.");
        }

        return certificate;
    }
}