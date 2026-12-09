using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Localization;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// ADM-01 (ADR 0044): the workspace at a glance for its Owners and Admins (the /Workspace folder policy), at
/// <c>/w/{slug}/dashboard</c>: members, guides, storage and the latest entries of the audit log.
/// </summary>
public sealed class DashboardModel(CurrentWorkspace current, WorkspaceDashboardService dashboards, AuditLogService auditLog, IStringLocalizer<SharedResource> l) : PageModel
{
    public const int RecentActivity = 8;

    public WorkspaceSession Session { get; private set; } = null!;

    public WorkspaceDashboard Dashboard { get; private set; } = null!;

    public IReadOnlyList<AuditLogEntry> Recent { get; private set; } = [];

    /// <summary>ADM-01 (ADR 0075): the recordings chart's days, as the chart script reads them.</summary>
    public IReadOnlyList<RecordingsChartDay> RecordingDays { get; private set; } = [];

    /// <summary>ADM-01 (ADR 0075): the recordings chart in words, for screen readers.</summary>
    public string RecordingsSummary { get; private set; } = string.Empty;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        Session = session;
        Dashboard = await dashboards.GetAsync(session.WorkspaceId, cancellationToken);
        Recent = (await auditLog.ListAsync(new AuditFilter(session.WorkspaceId), null, RecentActivity, cancellationToken)).Entries;
        RecordingDays = [.. (Dashboard.RecordingsByDay ?? []).Select(d => new RecordingsChartDay(d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Dates.DayMonth(d.Day), d.Count))];
        RecordingsSummary = Summary(RecordingDays);
        return Page();
    }

    private string Summary(IReadOnlyList<RecordingsChartDay> days)
    {
        if (days.Count == 0)
        {
            return l["No recordings yet."];
        }

        var total = days.Sum(d => d.Count);
        if (total == 0)
        {
            return l["Recordings per day from {0} to {1}: none.", days[0].Label, days[^1].Label];
        }

        var busiest = days.MaxBy(d => d.Count)!;
        return l["Recordings per day from {0} to {1}: {2} in all, the most on {3} ({4}).", days[0].Label, days[^1].Label, total, busiest.Label, busiest.Count];
    }
}

/// <summary>ADM-01 (ADR 0075): a day of the recordings chart: the day (yyyy-mm-dd), how it is shown, and how many.</summary>
public sealed record RecordingsChartDay(string Day, string Label, int Count);
