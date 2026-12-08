using System.Globalization;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Analytics;
using Nabu.Web.Localization;

namespace Nabu.Web.Analytics;

/// <summary>One day of the chart, as its script draws it: the day's label in the reader's language, and its counts.</summary>
public sealed record ViewsChartDay(string Day, string Label, int Views, int Visitors);

/// <summary>
/// ANL-01 (ADR 0063): the views-per-day chart of a report: one column a day, drawn by Chart.js from these figures,
/// described in words for screen readers (<see cref="Summary"/>) and repeated in a table under it.
/// </summary>
public sealed record ViewsChart(IReadOnlyList<ViewsChartDay> Days, string Summary)
{
    public static ViewsChart For(IReadOnlyList<ViewDay> days, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(days);
        ArgumentNullException.ThrowIfNull(l);
        var chart = days.Select(d => new ViewsChartDay(d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Dates.DayMonth(d.Day), d.Views, d.Visitors)).ToList();
        var total = days.Sum(d => d.Views);
        string summary;
        if (days.Count == 0)
        {
            summary = l["No views yet."];
        }
        else if (total == 0)
        {
            summary = l["Views per day from {0} to {1}: none.", chart[0].Label, chart[^1].Label];
        }
        else
        {
            var busiest = chart.MaxBy(d => d.Views)!;
            summary = l["Views per day from {0} to {1}: {2} in all, the most on {3} ({4}).", chart[0].Label, chart[^1].Label, total, busiest.Label, busiest.Views];
        }

        return new ViewsChart(chart, summary);
    }
}
