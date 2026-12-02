using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BookingEngine.Worker;

public static class WorkerDatabaseServiceCollectionExtensions
{
    public static IServiceCollection AddWorkerDbContext(this IServiceCollection services, string connectionString)
    {
        services.AddScoped<AppDbContext>(provider =>
        {
            var tenantContext = provider.GetRequiredService<ITenantContext>();
            var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
            optionsBuilder
                .UseNpgsqlWithBookingEngineRetries(connectionString)
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(provider.GetServices<IInterceptor>());

            return new AppDbContext(optionsBuilder.Options, tenantContext);
        });

        return services;
    }
}