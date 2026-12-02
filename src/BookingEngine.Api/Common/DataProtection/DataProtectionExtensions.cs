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
        string? redisConnectionString)
    {
        services.AddDataProtection()
            .SetApplicationName("BookingEngine");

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
}