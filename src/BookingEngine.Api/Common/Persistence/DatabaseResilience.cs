using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace BookingEngine.Api.Common.Persistence;

public static class DatabaseResilience
{
    public static DbContextOptionsBuilder UseNpgsqlWithBookingEngineRetries(
        this DbContextOptionsBuilder options,
        string connectionString)
    {
        options.UseNpgsql(
            connectionString,
            npgsql => npgsql.EnableRetryOnFailure(
                maxRetryCount: 3,
                maxRetryDelay: TimeSpan.FromSeconds(5),
                errorCodesToAdd: null));

        return options;
    }
}