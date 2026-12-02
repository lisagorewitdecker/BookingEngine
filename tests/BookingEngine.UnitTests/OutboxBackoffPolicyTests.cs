using Xunit;
using BookingEngine.Worker;

namespace BookingEngine.UnitTests;

/// <summary>
/// Tests for exponential backoff delay computation in the OutboxBackoffPolicy.
/// Verifies that:
/// - Delays increase exponentially: 2s, 4s, 8s, 16s, 32s, 60s (capped)
/// - Backoff is deterministic (same attempt count always produces same delay)
/// - Maximum delay is 60 seconds
/// </summary>
public sealed class OutboxBackoffPolicyTests
{
    [Fact]
    public void ComputeDelay_FirstAttempt_Returns2Seconds()
    {
        var delay = OutboxBackoffPolicy.ComputeDelay(1);
        Assert.Equal(TimeSpan.FromSeconds(2), delay);
    }

    [Fact]
    public void ComputeDelay_SecondAttempt_Returns4Seconds()
    {
        var delay = OutboxBackoffPolicy.ComputeDelay(2);
        Assert.Equal(TimeSpan.FromSeconds(4), delay);
    }

    [Fact]
    public void ComputeDelay_ThirdAttempt_Returns8Seconds()
    {
        var delay = OutboxBackoffPolicy.ComputeDelay(3);
        Assert.Equal(TimeSpan.FromSeconds(8), delay);
    }

    [Fact]
    public void ComputeDelay_FourthAttempt_Returns16Seconds()
    {
        var delay = OutboxBackoffPolicy.ComputeDelay(4);
        Assert.Equal(TimeSpan.FromSeconds(16), delay);
    }

    [Fact]
    public void ComputeDelay_FifthAttempt_Returns32Seconds()
    {
        var delay = OutboxBackoffPolicy.ComputeDelay(5);
        Assert.Equal(TimeSpan.FromSeconds(32), delay);
    }

    [Fact]
    public void ComputeDelay_SixthAttempt_Returns60SecondsCap()
    {
        var delay = OutboxBackoffPolicy.ComputeDelay(6);
        Assert.Equal(TimeSpan.FromSeconds(60), delay);
    }

    [Fact]
    public void ComputeDelay_Beyond6Attempts_CappedAt60Seconds()
    {
        for (int i = 7; i <= 20; i++)
        {
            var delay = OutboxBackoffPolicy.ComputeDelay(i);
            Assert.Equal(TimeSpan.FromSeconds(60), delay);
        }
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(int.MaxValue)]
    public void ComputeDelay_VeryLargeAttemptCount_RemainsCappedAt60Seconds(int attemptCount)
    {
        var delay = OutboxBackoffPolicy.ComputeDelay(attemptCount);

        Assert.Equal(TimeSpan.FromSeconds(60), delay);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 32)]
    [InlineData(6, 60)]
    [InlineData(10, 60)]
    public void ComputeDelay_DeterministicForSameAttempt(int attemptCount, int expectedSeconds)
    {
        var delay1 = OutboxBackoffPolicy.ComputeDelay(attemptCount);
        var delay2 = OutboxBackoffPolicy.ComputeDelay(attemptCount);

        Assert.Equal(delay1, delay2);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay1);
    }

    [Fact]
    public void ComputeDelay_NeverNegative()
    {
        for (int i = 1; i <= 20; i++)
        {
            var delay = OutboxBackoffPolicy.ComputeDelay(i);
            Assert.True(delay >= TimeSpan.Zero);
        }
    }
}
