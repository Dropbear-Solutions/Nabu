using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// ADM-01 (ADR 0044): the workspace at a glance for its Owners and Admins (the /Workspace folder policy), at
/// <c>/w/{slug}/dashboard</c>: members, guides, storage and the latest entries of the audit log.
/// </summary>
public sealed class DashboardModel(CurrentWorkspace current, WorkspaceDashboardService dashboards, AuditLogService auditLog) : PageModel
{
    public const int RecentActivity = 8;

    public WorkspaceSession Session { get; private set; } = null!;

    public WorkspaceDashboard Dashboard { get; private set; } = null!;

    public IReadOnlyList<AuditLogEntry> Recent { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        Session = session;
        Dashboard = await dashboards.GetAsync(session.WorkspaceId, cancellationToken);
        Recent = (await auditLog.ListAsync(new AuditFilter(session.WorkspaceId), null, RecentActivity, cancellationToken)).Entries;
        return Page();
    }
}
