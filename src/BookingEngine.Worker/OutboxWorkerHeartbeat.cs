using System.Globalization;

namespace BookingEngine.Worker;

public sealed class OutboxWorkerHeartbeat(
    string? heartbeatFilePath,
    TimeProvider timeProvider,
    ILogger<OutboxWorkerHeartbeat> logger)
{
    private static readonly TimeSpan MinimumWriteInterval = TimeSpan.FromSeconds(10);
    private readonly object sync = new();
    private DateTimeOffset? lastAttemptUtc;

    public void Beat()
    {
        if (string.IsNullOrWhiteSpace(heartbeatFilePath))
        {
            return;
        }

        lock (sync)
        {
            var nowUtc = timeProvider.GetUtcNow();
            if (lastAttemptUtc is { } previousAttemptUtc && nowUtc - previousAttemptUtc < MinimumWriteInterval)
            {
                return;
            }

            lastAttemptUtc = nowUtc;

            try
            {
                var directory = Path.GetDirectoryName(heartbeatFilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(heartbeatFilePath, nowUtc.ToString("O", CultureInfo.InvariantCulture));
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to write outbox worker heartbeat file {HeartbeatFilePath}.", heartbeatFilePath);
            }
        }
    }
}