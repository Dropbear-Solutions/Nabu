namespace Nabu.Recorder.Core.Upload;

/// <summary>
/// DSK-06 (ADR 0068): how long to wait before trying an upload again: 30 seconds, then twice as long each time up to an
/// hour, each wait 20 % shorter or longer at random so that many recorders coming back online do not all call at once.
/// A server that says when to come back (<c>Retry-After</c>, on 429 and 503) is waited for, up to the hour.
/// </summary>
public sealed class RetrySchedule(Func<double>? random = null)
{
    public static readonly TimeSpan First = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Longest = TimeSpan.FromHours(1);
    public const double Jitter = 0.2;

    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    /// <summary>The wait before attempt <paramref name="failures"/> + 1, after that many failures in a row (at least 1).</summary>
    public TimeSpan Delay(int failures, TimeSpan? retryAfter = null)
    {
        if (retryAfter is { } after && after > TimeSpan.Zero)
        {
            return after < Longest ? after : Longest;
        }

        var exponent = Math.Clamp(failures - 1, 0, 30);
        var seconds = Math.Min(First.TotalSeconds * Math.Pow(2, exponent), Longest.TotalSeconds);
        var factor = 1 + (((_random() * 2) - 1) * Jitter);
        return TimeSpan.FromSeconds(seconds * factor);
    }
}
