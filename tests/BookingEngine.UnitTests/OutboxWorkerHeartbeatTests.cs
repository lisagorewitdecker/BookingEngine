using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using BookingEngine.Worker;

namespace BookingEngine.UnitTests;

public sealed class OutboxWorkerHeartbeatTests
{
    [Fact]
    public void Beat_WritesAndRefreshesFileNoMoreThanEveryTenSeconds()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var filePath = Path.Combine(directory, "outbox-worker.heartbeat");
        var nowUtc = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(nowUtc);
        var heartbeat = new OutboxWorkerHeartbeat(filePath, timeProvider, NullLogger<OutboxWorkerHeartbeat>.Instance);

        heartbeat.Beat();
        var firstHeartbeat = File.ReadAllText(filePath);
        Assert.Equal(nowUtc.ToString("O", CultureInfo.InvariantCulture), firstHeartbeat);

        timeProvider.Advance(TimeSpan.FromSeconds(9));
        heartbeat.Beat();
        Assert.Equal(firstHeartbeat, File.ReadAllText(filePath));

        timeProvider.Advance(TimeSpan.FromSeconds(1));
        heartbeat.Beat();
        Assert.Equal(timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), File.ReadAllText(filePath));

        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void Beat_DoesNotThrowWhenPathIsNotWritable()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var blockingFile = Path.Combine(directory, "not-a-directory");
        File.WriteAllText(blockingFile, "blocker");
        var heartbeat = new OutboxWorkerHeartbeat(
            Path.Combine(blockingFile, "outbox-worker.heartbeat"),
            TimeProvider.System,
            NullLogger<OutboxWorkerHeartbeat>.Instance);

        var exception = Record.Exception(heartbeat.Beat);

        Assert.Null(exception);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void Beat_DoesNothingWhenFilePathIsNotConfigured()
    {
        var heartbeat = new OutboxWorkerHeartbeat(null, TimeProvider.System, NullLogger<OutboxWorkerHeartbeat>.Instance);

        var exception = Record.Exception(heartbeat.Beat);

        Assert.Null(exception);
    }
}