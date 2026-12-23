using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Pages;
using Nabu.Web.Guides;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Pages;

/// <summary>
/// PAG-01 to PAG-04 (ADR 0059): a page as one reader reads it: its blocks, the guides on it as the reader may read
/// each of them now (PAG-03), and a table of contents of its headings and guides (PAG-04).
/// </summary>
[Authorize(Policy = Policies.PageView)]
[HoneyTraps.OpensItem] // SEC-20
public sealed class ViewerModel(
    PageContentBuilder builder,
    PageService pages,
    TrashService trash,
    PageTemplateService templates,
    Nabu.Infrastructure.Analytics.ViewRecorder views,
    Microsoft.Extensions.Options.IOptions<Nabu.Infrastructure.Exports.ExportOptions> exportOptions,
    IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>ADR 0074: the Export menu offers PDF only where the server prints it.</summary>
    public bool PdfEnabled => exportOptions.Value.PdfEnabled;

    public PageAccess Access { get; private set; } = null!;

    /// <summary>LIB-04 (ADR 0074): the page's tags.</summary>
    public IReadOnlyList<TagView> Tags { get; private set; } = [];

    /// <summary>LIB-07 (ADR 0074): whether the page is one of the reader's favourites.</summary>
    public bool IsFavourite { get; private set; }

    /// <summary>PAG-05 (ADR 0074): admins may save the page as a template of the workspace.</summary>
    public bool CanSaveAsTemplate => Nabu.Core.Workspaces.WorkspacePermissions.CanManageSettings(Access.Role);

    public PageContent Document { get; private set; } = null!;

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetPageAccess();
        Document = await builder.BuildAsync(Access, cancellationToken);
        (Tags, IsFavourite) = await pages.TagsAndFavouriteAsync(Access, cancellationToken);
        // PAG-02: only a page that shows a player allows it (never on a server that shows uploaded videos only).
        if (Document.Blocks.OfType<PageVideo>().Any(v => v.PlayerUrl is not null))
        {
            SecurityHeaders.AllowVideoPlayers(HttpContext);
        }

        // ANL-01 (ADR 0074): someone read it, unless all they saw is that it waits for approval.
        if (!Document.NotPublished)
        {
            await views.RecordAsync(Analytics.ViewRequests.From(HttpContext, Access.Page, Access.UserId, Core.Analytics.ViewSource.Viewer), cancellationToken);
        }
    }

    /// <summary>PAG-05 (ADR 0074): saves the page as a template of the workspace (admins).</summary>
    public async Task<IActionResult> OnPostSaveTemplateAsync(string? name, string? description, CancellationToken cancellationToken)
    {
        Access = HttpContext.GetPageAccess();
        var result = await templates.SaveAsync(Access, name, description, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded
            ? l["Saved as the template “{0}”. Members can now start pages from it.", result.Value!.Name].Value
            : result.Error;
        return RedirectToPage(new { pageId = Access.Page.Id });
    }

    /// <summary>LIB-08: moves the page to the trash (Manage needed) and returns to the library, where "Undo" restores it.</summary>
    public async Task<IActionResult> OnPostTrashAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetPageAccess();
        var result = await trash.DeletePageAsync(Access, cancellationToken);
        if (!result.Succeeded)
        {
            TempData["ErrorMessage"] = result.Error;
            return RedirectToPage(new { pageId = Access.Page.Id });
        }

        TempData["StatusMessage"] = l["“{0}” was moved to the trash.", Access.Page.Title].Value;
        if (result.Value is { } entryId)
        {
            TempData[TrashModel.UndoKey] = entryId;
        }

        return RedirectToPage("/Index", new { folder = Access.Page.FolderId });
    }
}
