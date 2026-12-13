using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Pages;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// PAG-05 (ADR 0074): admins see the workspace's own page templates and delete those no longer wanted. Templates are
/// added from a page ("Save as template").
/// </summary>
public sealed class TemplatesModel(CurrentWorkspace current, PageTemplateService templates, IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<WorkspaceTemplateItem> Templates { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        Templates = await templates.ListAsync(session.WorkspaceId, cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await templates.DeleteAsync(session.WorkspaceId, session.UserId, session.Role, id, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Template deleted."].Value : result.Error;
        return RedirectToPage();
    }
}
