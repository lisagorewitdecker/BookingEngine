extern alias worker;

using System.Reflection;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Contracts;
using BookingEngine.IntegrationTests.Infrastructure;
using worker::BookingEngine.Worker;
using worker::BookingEngine.Worker.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BookingEngine.IntegrationTests;

[CollectionDefinition("Outbox worker recovery", DisableParallelization = true)]
public sealed class OutboxWorkerRecoveryCollection : ICollectionFixture<BookingEngineWebAppFactory>;

[Collection("Outbox worker recovery")]
public sealed class OutboxWorkerRecoveryTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task DelayedFailureBacksOffAndSuccessfulRetryClearsError()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), EventType = "test",
            Payload = "{}", OccurredAtUtc = DateTimeOffset.UtcNow
        };
        db.OutboxMessages.Add(message);
        await db.SaveChangesAsync();

        var broadcaster = new DelayedBroadcaster();
        var worker = new OutboxProcessorWorker(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OutboxWorkerOptions()), NullLogger<OutboxProcessorWorker>.Instance, broadcaster);
        var process = typeof(OutboxProcessorWorker).GetMethod("ProcessBatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task RunBatch() => await (Task<int>)process.Invoke(worker, [CancellationToken.None])!;

        try
        {
            await RunBatch();
            db.ChangeTracker.Clear();
            var failed = await db.OutboxMessages.SingleAsync(x => x.Id == message.Id);
            Assert.Equal(1, failed.AttemptCount);
            Assert.NotNull(failed.LastError);
            Assert.True(failed.NextAttemptAtUtc > broadcaster.FailedAt);

            await RunBatch();
            Assert.Equal(1, broadcaster.Calls);

            failed.NextAttemptAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
            await RunBatch();
            db.ChangeTracker.Clear();
            var recovered = await db.OutboxMessages.SingleAsync(x => x.Id == message.Id);
            Assert.NotNull(recovered.ProcessedAtUtc);
            Assert.Null(recovered.NextAttemptAtUtc);
            Assert.Null(recovered.LastError);
            Assert.Equal(2, broadcaster.Calls);
        }
        finally
        {
            await db.OutboxMessages.Where(x => x.Id == message.Id).ExecuteDeleteAsync();
        }
    }

    private sealed class DelayedBroadcaster : IOutboxBroadcaster
    {
        public int Calls { get; private set; }
        public DateTimeOffset FailedAt { get; private set; }

        public async Task BroadcastAsync(OutboxBroadcastRequest request, CancellationToken cancellationToken)
        {
            if (++Calls == 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                FailedAt = DateTimeOffset.UtcNow;
                throw new HttpRequestException("Temporary failure");
            }
        }
    }
}