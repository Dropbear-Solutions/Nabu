using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Guides;
using Nabu.Web.Analytics;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Guides;

/// <summary>
/// ANL-01 and ANL-02 (ADR 0063): how often a guide is read, for the people who can edit it, over the last 7, 30 or 90
/// days. In a workspace that names readers, the people who manage the guide also see which members read it.
/// </summary>
[Authorize(Policy = Policies.GuideEdit)]
public sealed class AnalyticsModel(AnalyticsReports reports, IOptions<AnalyticsOptions> options, IStringLocalizer<SharedResource> l) : PageModel
{
    public GuideAccess Access { get; private set; } = null!;

    public GuideAnalytics Report { get; private set; } = null!;

    public ViewsChart Chart { get; private set; } = null!;

    /// <summary>How many days readings are kept, so the page can say how far back its list of readers goes.</summary>
    public int RetentionDays => options.Value.ViewRetentionDays;

    [BindProperty(SupportsGet = true)]
    public int? Days { get; set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetGuideAccess();
        Report = await reports.ForGuideAsync(Access.Guide.Id, Access.Guide.WorkspaceId, AnalyticsReports.PeriodOf(Days), Access.CanManage, cancellationToken);
        Chart = ViewsChart.For(Report.Days, l);
    }
}
