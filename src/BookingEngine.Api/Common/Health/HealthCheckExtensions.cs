using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BookingEngine.Api.Common.Health;

public static class HealthCheckExtensions
{
    public static IServiceCollection AddBookingEngineHealthChecks(
        this IServiceCollection services,
        string postgresConnectionString,
        string? redisConnectionString)
    {
        var healthChecks = services.AddHealthChecks()
            .AddCheck(
                "postgres",
                new PostgresHealthCheck(postgresConnectionString),
                HealthStatus.Unhealthy,
                ["ready"]);

        if (!string.IsNullOrWhiteSpace(redisConnectionString))
        {
            healthChecks.AddCheck<RedisHealthCheck>(
                "redis",
                HealthStatus.Degraded,
                ["ready"]);
        }

        return services;
    }
}