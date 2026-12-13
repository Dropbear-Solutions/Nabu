using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Pages;
using Nabu.Web.Accounts;
using Nabu.Web.Endpoints;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages;

/// <summary>
/// Home: the library of the signed-in user's workspace (LIB-01): every guide they can see, one folder of the tree
/// (LIB-03) or their favourites (LIB-07), with full-text search (LIB-02), filters (LIB-05) and order (LIB-06), all in
/// the query string so any view can be bookmarked and shared. "New manual guide" (EDT-03) makes the guide in the open
/// folder when the person may add to it, "Import from Scribe" (EXP-10) makes it from a Scribe export there through the
/// import API, and "New page" a page from a template (PAG-01, PAG-05); the view's pages are
/// listed above its guides. Anonymous visitors go to sign-in (or set-up on a new server). USR-07 (ADR 0025): a Guest
/// gets 404 here and has "Shared with you" (<see cref="SharedWithYouModel"/>) instead.
/// </summary>
[AllowAnonymous]
public sealed class IndexModel(
    AccountService accounts,
    CurrentWorkspace current,
    GuideLibrary library,
    GuideService guides,
    FolderCommands folders,
    PageService pages,
    PageTemplateService pageTemplates,
    Nabu.Infrastructure.Ai.AiSettingsService ai,
    Microsoft.Extensions.Options.IOptions<Nabu.Infrastructure.Exports.ExportOptions> exportOptions,
    IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>LIB-09: whether this server makes PDFs, for the bulk export.</summary>
    public bool PdfEnabled => exportOptions.Value.PdfEnabled;

    public const string FavouritesView = "favourites";

    /// <summary>The search box. Not "page": that name belongs to Razor Pages' own route value.</summary>
    [BindProperty(SupportsGet = true, Name = "q")]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true, Name = "sort")]
    public string? Sort { get; set; }

    [BindProperty(SupportsGet = true, Name = "p")]
    public int PageNumber { get; set; } = 1;

    /// <summary>
    /// NFR-03 (ADR 0080): the next page's cursor, which the "Next" link carries beside its number so the page after is
    /// found by the order's index however deep. A cursor that does not fit the order is ignored and the number used.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "after")]
    public string? After { get; set; }

    [BindProperty(SupportsGet = true, Name = "folder")]
    public Guid? FolderId { get; set; }

    [BindProperty(SupportsGet = true, Name = "view")]
    public string? View { get; set; }

    [BindProperty(SupportsGet = true, Name = "owner")]
    public Guid? OwnerId { get; set; }

    [BindProperty(SupportsGet = true, Name = "domain")]
    public string? Domain { get; set; }

    /// <summary>LIB-05: the desktop app guides were recorded in.</summary>
    [BindProperty(SupportsGet = true, Name = "app")]
    public string? App { get; set; }

    [BindProperty(SupportsGet = true, Name = "tag")]
    public Guid? TagId { get; set; }

    [BindProperty(SupportsGet = true, Name = "status")]
    public string? Status { get; set; }

    /// <summary>LIB-05: the first day of the date range of the last update, in the person's time zone.</summary>
    [BindProperty(SupportsGet = true, Name = "from")]
    public DateOnly? From { get; set; }

    /// <summary>LIB-05: the last day of the date range (included).</summary>
    [BindProperty(SupportsGet = true, Name = "to")]
    public DateOnly? To { get; set; }

    public WorkspaceSession? Session { get; private set; }

    public LibraryPage? Library { get; private set; }

    public LibrarySort Order { get; private set; }

    public StatusFilter StatusValue { get; private set; }

    public LibraryFilterOptions? Options { get; private set; }

    /// <summary>LIB-03: the folders the person can see, for the tree.</summary>
    public IReadOnlyList<FolderView> Folders { get; private set; } = [];

    /// <summary>The open folder, if any.</summary>
    public FolderView? CurrentFolder { get; private set; }

    /// <summary>The folders above the open one that the person can see, from the top.</summary>
    public IReadOnlyList<FolderView> Breadcrumb { get; private set; } = [];

    /// <summary>The folders in the open folder, shown above its guides when browsing.</summary>
    public IReadOnlyList<FolderView> Subfolders { get; private set; } = [];

    /// <summary>ADR 0074: which page of the view's pages is shown (they are paged on their own, above the guides).</summary>
    [BindProperty(SupportsGet = true, Name = "pp")]
    public int PagesPageNumber { get; set; } = 1;

    /// <summary>PAG-01: the pages of this view, listed above its guides.</summary>
    public IReadOnlyList<PageListItem> PageItems => PageList?.Items ?? [];

    /// <summary>ADR 0074: the view's pages, a page of them at a time.</summary>
    public PageListPage? PageList { get; private set; }

    /// <summary>PAG-05: the templates a new page can start from, in the person's language.</summary>
    public IReadOnlyList<PageTemplate> Templates => PageTemplates.All(l);

    /// <summary>PAG-05 (ADR 0074): the workspace's own templates, shown after the built-in ones.</summary>
    public IReadOnlyList<WorkspaceTemplateItem> WorkspaceTemplates { get; private set; } = [];

    public bool IsFavourites => string.Equals(View, FavouritesView, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether any filter beyond the folder or view is on (the filters panel starts open).</summary>
    public bool HasFilters => OwnerId is not null || !string.IsNullOrEmpty(Domain) || !string.IsNullOrEmpty(App) || TagId is not null || StatusValue != StatusFilter.Active || From is not null || To is not null;

    /// <summary>Viewers read guides; everyone else can also create them.</summary>
    public bool CanCreate => Session is not null && WorkspacePermissions.CanRecord(Session.Role);

    /// <summary>AI-06: "Make a document with AI" for the selected guides, while AI is on for the workspace.</summary>
    public bool ShowAiDocument { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return await accounts.AnyUsersAsync(cancellationToken) ? RedirectToPage("/Account/Login") : RedirectToPage("/Setup/Index");
        }

        Session = await current.GetAsync(cancellationToken);
        if (Session is null)
        {
            return Page();
        }

        if (Session.Role == WorkspaceRole.Guest)
        {
            // USR-07: Guests never browse or search the library.
            return NotFound();
        }

        Order = GuideEndpoints.TryParseSort(Sort, out var order) ? order : LibrarySort.Newest;
        StatusValue = GuideEndpoints.TryParseStatus(Status, out var status) ? status : StatusFilter.Active;
        Folders = await folders.TreeAsync(Session.WorkspaceId, Session.UserId, Session.Role, cancellationToken);
        ShowAiDocument = CanCreate && (await ai.StatusAsync(Session.WorkspaceId, cancellationToken)).Visible;
        if (FolderId is { } folderId)
        {
            CurrentFolder = Folders.FirstOrDefault(f => f.Id == folderId);
            if (CurrentFolder is null)
            {
                // A folder the person cannot see does not exist for them.
                return NotFound();
            }

            var path = new List<FolderView>();
            for (var parent = CurrentFolder.ParentId; parent is { } id && Folders.FirstOrDefault(f => f.Id == id) is { } folder; parent = folder.ParentId)
            {
                path.Insert(0, folder);
            }

            Breadcrumb = path;
        }

        var query = new LibraryQuery(
            Search, Order, PageNumber, GuideLibrary.DefaultPageSize, FolderId, IsFavourites, OwnerId, Domain, TagId, StatusValue,
            From is { } from ? User.StartOfUserDayUtc(from) : null,
            To is { } to && to < DateOnly.MaxValue ? User.StartOfUserDayUtc(to.AddDays(1)) : null,
            App: string.IsNullOrEmpty(App) ? null : App);
        if (CurrentFolder is not null && !query.IsFiltered)
        {
            Subfolders = [.. Folders.Where(f => f.ParentId == CurrentFolder.Id)];
        }

        if (PageNumber > 1 && LibraryCursor.TryParse(After, Order, out var after))
        {
            query = query with { After = after };
        }

        Library = await library.ListAsync(Session.WorkspaceId, Session.UserId, Session.Role, query, cancellationToken);
        if (Library.Page == 0)
        {
            // A page found by its cursor has no number of its own: it is the one the link said.
            Library = Library with { Page = PageNumber };
        }

        PageList = await pages.ListAsync(Session.WorkspaceId, Session.UserId, Session.Role, query with { Page = PagesPageNumber, PageSize = PageService.DefaultPageSize }, cancellationToken);
        Options = await library.FilterOptionsAsync(Session.WorkspaceId, Session.UserId, Session.Role, cancellationToken);
        if (CanCreate)
        {
            WorkspaceTemplates = await pageTemplates.ListAsync(Session.WorkspaceId, cancellationToken);
        }

        return Page();
    }

    /// <summary>EDT-03: creates an empty draft guide, in the open folder if the person may add to it, and opens it.</summary>
    public async Task<IActionResult> OnPostNewGuideAsync(Guid? folder, CancellationToken cancellationToken)
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return RedirectToPage("/Account/Login");
        }

        Session = await current.GetAsync(cancellationToken);
        if (Session is null)
        {
            return RedirectToPage();
        }

        var result = await guides.CreateAsync(Session.WorkspaceId, Session.UserId, Session.Role, title: null, descriptionHtml: null, cancellationToken, folder);
        if (!result.Succeeded)
        {
            TempData["ErrorMessage"] = result.Error;
            return RedirectToPage();
        }

        // EDT-03: a new manual guide opens in the editor, ready for its first step.
        return RedirectToPage("/Guides/Editor", new { guideId = result.Value!.Id });
    }

    /// <summary>PAG-01 and PAG-05: makes a page from a template, in the open folder if the person may add to it, and opens it.</summary>
    public async Task<IActionResult> OnPostNewPageAsync(Guid? folder, string? title, string? template, CancellationToken cancellationToken)
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return RedirectToPage("/Account/Login");
        }

        Session = await current.GetAsync(cancellationToken);
        if (Session is null)
        {
            return RedirectToPage();
        }

        var result = await pages.CreateAsync(Session.WorkspaceId, Session.UserId, Session.Role, title, folder, template, cancellationToken);
        if (!result.Succeeded)
        {
            TempData["ErrorMessage"] = result.Error;
            return RedirectToPage(new { folder });
        }

        return RedirectToPage("/Pages/Editor", new { pageId = result.Value!.Id });
    }

    /// <summary>What a folder is called in the tree and the heading: personal spaces by whose they are.</summary>
    public string FolderName(FolderView folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return folder.Kind != FolderKind.Personal ? folder.Name
            : folder.OwnerUserId == Session?.UserId ? l["Your personal space"]
            : l["{0}'s personal space", folder.OwnerName ?? string.Empty];
    }

    /// <summary>A folder with the visible folders above it, such as "Finance / Payroll", for lists of places.</summary>
    public string FolderPath(FolderView folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var names = new List<string> { FolderName(folder) };
        for (var parent = folder.ParentId; parent is { } id && Folders.FirstOrDefault(f => f.Id == id) is { } above; parent = above.ParentId)
        {
            names.Insert(0, FolderName(above));
        }

        return string.Join(" / ", names);
    }

    /// <summary>LIB-03: where the open folder may be moved: folders the person may add to, except itself and what is in it.</summary>
    public IEnumerable<FolderView> MoveTargets()
    {
        var excluded = new HashSet<Guid>();
        if (CurrentFolder is { } open)
        {
            excluded.Add(open.Id);
            for (var added = true; added;)
            {
                added = false;
                foreach (var f in Folders.Where(f => f.ParentId is { } p && excluded.Contains(p) && !excluded.Contains(f.Id)))
                {
                    excluded.Add(f.Id);
                    added = true;
                }
            }
        }

        return Folders.Where(f => f.CanCreateIn && !excluded.Contains(f.Id)).OrderBy(FolderPath, StringComparer.CurrentCultureIgnoreCase);
    }

    /// <summary>The address of this view with some values changed (null removes a value; defaults are left out).</summary>
    public string? ViewUrl(int? page = null, Guid? folder = null, bool keepFolder = true, string? view = null, bool keepView = true, bool keepFilters = true, int? pagesPage = null, string? after = null) =>
        Url.Page("/Index", new
        {
            folder = keepFolder ? FolderId : folder,
            view = keepView ? (IsFavourites ? FavouritesView : null) : view,
            q = keepFilters && !string.IsNullOrEmpty(Library?.Search) ? Library.Search : null,
            sort = keepFilters && Order != LibrarySort.Newest ? Order.ToString().ToLowerInvariant() : null,
            owner = keepFilters ? OwnerId : null,
            domain = keepFilters && !string.IsNullOrEmpty(Domain) ? Domain : null,
            app = keepFilters && !string.IsNullOrEmpty(App) ? App : null,
            tag = keepFilters ? TagId : null,
            status = keepFilters && StatusValue != StatusFilter.Active ? StatusValue.ToString().ToLowerInvariant() : null,
            from = keepFilters && From is { } from ? from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null,
            to = keepFilters && To is { } to ? to.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null,
            p = page is > 1 ? page : null,
            pp = pagesPage is > 1 ? pagesPage : null,
            after = page is > 1 ? after : null,
        });

    /// <summary>The address of another page of the same view.</summary>
    public string? PageUrl(int number) => ViewUrl(
        page: number,
        pagesPage: PagesPageNumber,
        after: Library is { Next: { } next } && number == Library.Page + 1 ? next.Encode() : null);

    /// <summary>ADR 0074: the address of another page of the view's list of pages, keeping the guides' page.</summary>
    public string? PagesPageUrl(int number) => ViewUrl(page: Library?.Page, pagesPage: number);

    /// <summary>The address of a folder, keeping the order but no search or filters.</summary>
    public string? FolderUrl(Guid folderId) => Url.Page("/Index", new { folder = folderId, sort = Order != LibrarySort.Newest ? Order.ToString().ToLowerInvariant() : null });
}
