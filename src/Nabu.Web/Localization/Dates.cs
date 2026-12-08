using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-06: dates in the current culture's own order and words. "Medium" is the culture's long date without the
/// weekday and with short month names: 7 Dec 2026 (en-GB), Dec 7, 2026 (en-US), 7. Dez. 2026 (de-DE).
/// Convert to the person's time zone first (<c>User.ToUserTime</c>).
/// </summary>
public static partial class Dates
{
    private static readonly ConcurrentDictionary<string, string> Patterns = new(StringComparer.Ordinal);

    public static string Medium(DateTime value) =>
        value.ToString(MediumPattern(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture);

    public static string MediumWithTime(DateTime value) =>
        string.Create(CultureInfo.CurrentCulture, $"{Medium(value)} {value.ToString("t", CultureInfo.CurrentCulture)}");

    /// <summary>A day without its year, in the culture's order with a short month name: 8 Dec (en-GB), Dec 8 (en-US).</summary>
    public static string DayMonth(DateOnly day) =>
        day.ToString(CultureInfo.CurrentCulture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), CultureInfo.CurrentCulture);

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
