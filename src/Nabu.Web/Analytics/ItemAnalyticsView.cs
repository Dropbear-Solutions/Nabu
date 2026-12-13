using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Web.Analytics;

/// <summary>
/// ANL-01 and ANL-02 (ADR 0063; ADR 0074): what the report page of a guide or a page shows, for the one partial both
/// use: the item, its report, its chart, and how many days readings are kept, so the page can say how far back its list
/// of readers goes.
/// </summary>
public sealed record ItemAnalyticsView(IItemAccess Access, ItemAnalytics Report, ViewsChart Chart, int RetentionDays)
{
    public static async Task<ItemAnalyticsView> LoadAsync(
        IItemAccess access,
        AnalyticsReports reports,
        AnalyticsOptions options,
        int? days,
        IStringLocalizer l,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(options);
        var report = await reports.ForItemAsync(access.Item, access.WorkspaceId, AnalyticsReports.PeriodOf(days), access.CanManage, cancellationToken);
        return new ItemAnalyticsView(access, report, ViewsChart.For(report.Days, l), options.ViewRetentionDays);
    }
}
