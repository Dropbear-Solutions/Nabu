using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// Switches the current workspace for a user who belongs to several, and opens its library. USR-11 (ADR 0034): the
/// navbar's switcher links to each library instead (opening one makes it current); this form stays for old clients.
/// It checks membership of the chosen workspace itself, so it also works from a workspace that the person may not
/// enter until they set up two-factor sign-in (SEC-03).
/// </summary>
[Authorize]
public sealed class SwitchWorkspaceModel(CurrentWorkspace current) : PageModel
{
    public IActionResult OnGet() => RedirectToPage("/Index");

    public async Task<IActionResult> OnPostAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is { } session && session.All.Any(m => m.WorkspaceId == workspaceId))
        {
            current.Prefer(workspaceId);
        }

        return await current.GetAsync(cancellationToken) is { } chosen ? RedirectToPage("/Index", new { slug = chosen.Slug }) : RedirectToPage("/Index");
    }
}
