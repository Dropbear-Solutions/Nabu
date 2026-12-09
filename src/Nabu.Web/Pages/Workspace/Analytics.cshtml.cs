using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Analytics;
using Nabu.Web.Analytics;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// ANL-01 and ANL-03 (ADR 0063): how much the workspace's guides and (ADR 0074) pages are read, for its Owners and
/// Admins (the /Workspace folder policy), at <c>/w/{slug}/analytics</c>: views and unique viewers over the last 7, 30
/// or 90 days, and the guides and pages read most and least.
/// </summary>
public sealed class AnalyticsModel(CurrentWorkspace current, AnalyticsReports reports, IStringLocalizer<SharedResource> l) : PageModel
{
    public WorkspaceAnalytics Report { get; private set; } = null!;

    public ViewsChart Chart { get; private set; } = null!;

    [BindProperty(SupportsGet = true)]
    public int? Days { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        Report = await reports.ForWorkspaceAsync(session.WorkspaceId, AnalyticsReports.PeriodOf(Days), cancellationToken);
        Chart = ViewsChart.For(Report.Days, l);
        return Page();
    }
}
