namespace BookingEngine.Worker;

public static class OutboxBackoffPolicy
{
    /// <summary>
    /// Computes an exponential backoff delay capped at 60 seconds.
    /// </summary>
    /// <param name="attemptCount">The 1-based attempt count (after incrementing).</param>
    /// <returns>A TimeSpan representing the delay before the next retry attempt.</returns>
    /// <remarks>
    /// Backoff progression: 1st failure → 2s, 2nd → 4s, 3rd → 8s, 4th → 16s, 5th → 32s, 6th+ → 60s
    /// </remarks>
    public static TimeSpan ComputeDelay(int attemptCount)
    {
        var exponent = Math.Clamp(attemptCount - 1, 0, 5);
        var seconds = Math.Min(60, Math.Pow(2, exponent + 1));
        return TimeSpan.FromSeconds(seconds);
    }
}
