using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Library;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages;

/// <summary>
/// LIB-08 (ADR 0031): the trash of the current workspace. Each person sees what they could manage if it were not
/// deleted (admins see everything), restores it, or deletes it forever before its retention ends. The same is at
/// <c>/api/v1/trash</c> (ADR 0084). Entries of another workspace, and the trash for Guests, answer 404.
/// </summary>
[Authorize]
public sealed class TrashModel(CurrentWorkspace current, TrashService trash, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>TempData key for the trash entry an "Undo" button next to a status message restores.</summary>
    public const string UndoKey = "UndoTrashEntryId";

    [BindProperty(SupportsGet = true, Name = "after")]
    public string? After { get; set; }

    public WorkspaceSession? Session { get; private set; }

    public TrashList? Trash { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        Session = await current.GetAsync(cancellationToken);
        if (Session is null)
        {
            return RedirectToPage("/Index");
        }

        if (Session.Role == WorkspaceRole.Guest)
        {
            // USR-07 (ADR 0025): the trash is part of the library, which Guests do not have.
            return NotFound();
        }

        Trash = await trash.ListAsync(Session.WorkspaceId, Session.UserId, Session.Role, After, cancellationToken);
        return Page();
    }

    /// <summary>Restores an entry, then returns to <paramref name="returnUrl"/> (the "Undo" of a deletion) or the trash.</summary>
    public async Task<IActionResult> OnPostRestoreAsync(Guid id, string? returnUrl, CancellationToken cancellationToken)
    {
        Session = await current.GetAsync(cancellationToken);
        if (Session is null)
        {
            return RedirectToPage("/Index");
        }

        if (Session.Role == WorkspaceRole.Guest)
        {
            return NotFound();
        }

        var result = await trash.RestoreAsync(Session.UserId, id, Session.WorkspaceId, cancellationToken);
        if (result.Outcome == LibraryOutcome.Done)
        {
            TempData["StatusMessage"] = result.MovedToPersonalSpace
                ? l["“{0}” was restored to your personal space, because the folder it was in is in the trash.", result.Name].Value
                : l["“{0}” was restored.", result.Name].Value;
        }
        else
        {
            TempData["ErrorMessage"] = result.Error ?? l["That item is no longer in the trash."].Value;
        }

        return !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl) : RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteForeverAsync(Guid id, CancellationToken cancellationToken)
    {
        Session = await current.GetAsync(cancellationToken);
        if (Session is null)
        {
            return RedirectToPage("/Index");
        }

        if (Session.Role == WorkspaceRole.Guest)
        {
            return NotFound();
        }

        var result = await trash.DeleteForeverAsync(Session.UserId, id, Session.WorkspaceId, cancellationToken);
        TempData[result.Outcome == LibraryOutcome.Done ? "StatusMessage" : "ErrorMessage"] = result.Outcome switch
        {
            LibraryOutcome.Done => l["“{0}” was deleted forever.", result.Name].Value,
            LibraryOutcome.Refused => result.Error,
            _ => l["That item is no longer in the trash."].Value,
        };
        return RedirectToPage();
    }

    /// <summary>Where a deleted item was, in words; null when the person may not see that folder.</summary>
    public string? LocationText(TrashLocation? location) => location switch
    {
        null => null,
        { FolderId: null } => l["Top level"],
        { IsPersonal: true, PersonalSpaceOf: null } => l["Your personal space"],
        { IsPersonal: true } => l["{0}'s personal space", location.PersonalSpaceOf!],
        { InTrash: true } => l["{0} (in the trash)", location.Name!],
        _ => location.Name,
    };
}
