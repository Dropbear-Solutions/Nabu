namespace Nabu.Core.Notifications;

/// <summary>
/// COL-06 and NFR-08 (ADR 0041): when a person's daily digest goes out, in their own time zone. The digest of a day
/// goes out once the digest hour has come on that day where the person is, and holds what happened before that moment
/// (from the last <see cref="MaxAge"/> at most). Something that happens after it waits for the next day's digest.
/// Pure, so it is tested by example, clock changes included.
/// </summary>
public static class DigestSchedule
{
    /// <summary>
    /// A digest holds notifications from this long before its moment at most, so switching a type from "Never" to the
    /// daily digest does not email old news.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>
    /// The UTC moment of the digest of <paramref name="day"/>: <paramref name="hour"/> o'clock that day in
    /// <paramref name="timeZone"/> (an IANA ID; UTC when it is missing or unknown). An hour skipped by a clock change
    /// moves to the first time that exists.
    /// </summary>
    public static DateTime MomentUtc(DateOnly day, string? timeZone, int hour)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(hour);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(hour, 23);
        var local = day.ToDateTime(new TimeOnly(hour, 0), DateTimeKind.Unspecified);
        if (Zone(timeZone) is not { } zone)
        {
            return DateTime.SpecifyKind(local, DateTimeKind.Utc);
        }

        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(15);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>
    /// The day whose digest is due at <paramref name="utcNow"/>: today where the person is, once its digest moment has
    /// passed; null before then (the previous day's digest is the latest one due).
    /// </summary>
    public static DateOnly? DueDay(DateTime utcNow, string? timeZone, int hour)
    {
        utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        var today = DateOnly.FromDateTime(Zone(timeZone) is { } zone ? TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone) : utcNow);
        return utcNow >= MomentUtc(today, timeZone, hour) ? today : null;
    }

    private static TimeZoneInfo? Zone(string? timeZone) =>
        !string.IsNullOrEmpty(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone) ? zone : null;
}
