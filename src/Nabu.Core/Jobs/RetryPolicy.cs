namespace Nabu.Core.Jobs;

/// <summary>Exponential back-off with jitter for failed jobs: 30 s, 1 min, 2 min, ... capped at 1 hour.</summary>
public static class RetryPolicy
{
    public static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromHours(1);

    /// <param name="attempt">The attempt that just failed (1 for the first attempt).</param>
    /// <param name="jitter">A value in [0, 1) that spreads retries so failed jobs do not all retry together.</param>
    public static TimeSpan DelayAfter(int attempt, double jitter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var exponent = Math.Min(attempt - 1, 20);
        var delay = BaseDelay.TotalSeconds * Math.Pow(2, exponent);
        delay = Math.Min(delay, MaxDelay.TotalSeconds);
        return TimeSpan.FromSeconds(delay * (1 + (0.2 * Math.Clamp(jitter, 0, 1))));
    }
}
