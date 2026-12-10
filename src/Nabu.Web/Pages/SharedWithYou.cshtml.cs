using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Pages;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages;

/// <summary>
/// USR-07 (ADR 0025): a Guest's home, at <c>/w/{slug}/shared</c>: the guides and pages shared with them (on the item, or
/// on a folder above it, with them or with a team they are in), newest first, a page at a time. There is no folder tree,
/// no search and no filters: Guests get 404 on the library, its search and the member list. Everyone else has the
/// library, so this page sends them there.
/// </summary>
[Authorize(Policy = Policies.WorkspaceMember)]
public sealed class SharedWithYouModel(CurrentWorkspace current, GuideLibrary library, PageService pages) : PageModel
{
    [BindProperty(SupportsGet = true, Name = "p")]
    public int PageNumber { get; set; } = 1;

    [BindProperty(SupportsGet = true, Name = "pp")]
    public int PagesPageNumber { get; set; } = 1;

    public WorkspaceSession? Session { get; private set; }

    /// <summary>The guides shared with the Guest, a page at a time.</summary>
    public LibraryPage? Guides { get; private set; }

    /// <summary>The pages shared with the Guest, a page at a time.</summary>
    public PageListPage? Pages { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        Session = await current.GetAsync(cancellationToken);
        if (Session is null)
        {
            return NotFound();
        }

        if (Session.Role != WorkspaceRole.Guest)
        {
            return RedirectToPage(WorkspaceRoutes.LibraryPage);
        }

        // The permission service lets a Guest see only what is shared with them, so the library's own lists, with no
        // folder, search or filter, are exactly that.
        Guides = await library.ListAsync(Session.WorkspaceId, Session.UserId, Session.Role, new LibraryQuery(Page: PageNumber), cancellationToken);
        Pages = await pages.ListAsync(
            Session.WorkspaceId, Session.UserId, Session.Role, new LibraryQuery(Page: PagesPageNumber, PageSize: PageService.DefaultPageSize), cancellationToken);
        return Page();
    }

    /// <summary>The address of another page of the guides, keeping the page of the pages.</summary>
    public string? GuidesPageUrl(int number) => Url.Page(WorkspaceRoutes.SharedPage, new { p = number > 1 ? number : (int?)null, pp = PagesPageNumber > 1 ? PagesPageNumber : (int?)null });

    /// <summary>The address of another page of the pages, keeping the page of the guides.</summary>
    public string? PagesPageUrl(int number) => Url.Page(WorkspaceRoutes.SharedPage, new { p = PageNumber > 1 ? PageNumber : (int?)null, pp = number > 1 ? number : (int?)null });
}
