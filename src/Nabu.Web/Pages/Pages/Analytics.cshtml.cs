using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Pages;
using Nabu.Web.Analytics;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Pages;

/// <summary>
/// ANL-01 and ANL-02 (ADR 0074): how often a page is read, as a guide's report: for the people who can edit it, and
/// who read it for those who manage it where the workspace names readers.
/// </summary>
[Authorize(Policy = Policies.PageEdit)]
public sealed class AnalyticsModel(AnalyticsReports reports, IOptions<AnalyticsOptions> options, IStringLocalizer<SharedResource> l) : PageModel
{
    public PageAccess Access { get; private set; } = null!;

    public ItemAnalyticsView View { get; private set; } = null!;

    [BindProperty(SupportsGet = true)]
    public int? Days { get; set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetPageAccess();
        View = await ItemAnalyticsView.LoadAsync(Access, reports, options.Value, Days, l, cancellationToken);
    }
}
