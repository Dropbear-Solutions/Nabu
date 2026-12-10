using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Nabu.Core.Common;

/// <summary>
/// L10N-06: a date for a person, wherever it is written (a page, an export, a generated title, a message): moved from
/// UTC to their time zone (an IANA id; UTC when it is missing or unknown), then written in the current culture's own
/// order and words. "Medium" is the culture's long date without the weekday and with short month names: 7 Dec 2026
/// (en-GB), Dec 7, 2026 (en-US), 7. Dez. 2026 (de-DE).
/// </summary>
public static partial class LocalDates
{
    private static readonly ConcurrentDictionary<string, string> Patterns = new(StringComparer.Ordinal);

    /// <summary>The time zone with the IANA id <paramref name="timeZone"/>, or null (UTC) when it is missing or unknown.</summary>
    public static TimeZoneInfo? Zone(string? timeZone) =>
        !string.IsNullOrEmpty(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone) ? zone : null;

    /// <summary><paramref name="utc"/> as the clock shows it in <paramref name="timeZone"/>, or in UTC.</summary>
    public static DateTime ToLocal(DateTime utc, string? timeZone)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return Zone(timeZone) is { } zone ? TimeZoneInfo.ConvertTimeFromUtc(utc, zone) : utc;
    }

    /// <summary>The day of <paramref name="utc"/> in <paramref name="timeZone"/>, written medium in the current culture.</summary>
    public static string Medium(DateTime utc, string? timeZone) => Medium(ToLocal(utc, timeZone));

    /// <summary><paramref name="value"/> (already in the person's time zone), written medium in the current culture.</summary>
    public static string Medium(DateTime value) =>
        value.ToString(MediumPattern(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture);

    /// <summary>The culture's long date pattern without the day of the week, with abbreviated month names.</summary>
    public static string MediumPattern(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Patterns.GetOrAdd(culture.Name, _ =>
        {
            var pattern = Weekday().Replace(culture.DateTimeFormat.LongDatePattern, string.Empty);
            return pattern.Replace("MMMM", "MMM", StringComparison.Ordinal).Trim(' ', ',', '،');
        });
    }

    /// <summary>"dddd" with the separator that follows or precedes it.</summary>
    [GeneratedRegex(@"dddd[,،]?\s*|\s*[,،]?\s*dddd")]
    private static partial Regex Weekday();
}
