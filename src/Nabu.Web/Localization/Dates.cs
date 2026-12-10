using System.Globalization;
using Nabu.Core.Common;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-06: dates in the current culture's own order and words. "Medium" is the culture's long date without the
/// weekday and with short month names: 7 Dec 2026 (en-GB), Dec 7, 2026 (en-US), 7. Dez. 2026 (de-DE); exports and
/// background jobs write them the same way (<see cref="LocalDates"/>). Convert to the person's time zone first
/// (<c>User.ToUserTime</c>).
/// </summary>
public static class Dates
{
    public static string Medium(DateTime value) => LocalDates.Medium(value);

    public static string MediumWithTime(DateTime value) =>
        string.Create(CultureInfo.CurrentCulture, $"{Medium(value)} {value.ToString("t", CultureInfo.CurrentCulture)}");

    /// <summary>A day without its year, in the culture's order with a short month name: 8 Dec (en-GB), Dec 8 (en-US).</summary>
    public static string DayMonth(DateOnly day) =>
        day.ToString(CultureInfo.CurrentCulture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), CultureInfo.CurrentCulture);
}
