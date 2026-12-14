using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace BookingEngine.Api.Common.Health;

public sealed class RedisHealthCheck : IHealthCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private readonly Lazy<Task<IConnectionMultiplexer>> connectionMultiplexerTask;

    public RedisHealthCheck(Lazy<IConnectionMultiplexer> connectionMultiplexer)
    {
        connectionMultiplexerTask = new Lazy<Task<IConnectionMultiplexer>>(
            () => Task.Run(() => connectionMultiplexer.Value));
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Timeout);

        try
        {
            var connectionMultiplexer = await connectionMultiplexerTask.Value.WaitAsync(timeoutCts.Token);
            var database = connectionMultiplexer.GetDatabase();
            var ping = await database.PingAsync().WaitAsync(timeoutCts.Token);

            return HealthCheckResult.Healthy($"Redis ping completed in {ping.TotalMilliseconds:F0} ms.");
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Degraded("Redis check failed.", exception);
        }
    }
}