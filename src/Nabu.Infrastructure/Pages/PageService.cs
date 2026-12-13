using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Pages;

/// <summary>
/// PAG-02: how large uploaded files and videos may be (section <c>Pages</c>). The video limit stays under the 100 MB a
/// request may carry through Cloudflare's free and Pro plans, and under the limits <c>web.config</c> and the proxy
/// guides set.
/// </summary>
public sealed class PageOptions
{
    public const string SectionName = "Pages";

    public int MaxFileMegabytes { get; set; } = 25;

    public int MaxVideoMegabytes { get; set; } = 90;

    /// <summary>
    /// PAG-02 and DEP-12 (ADR 0074): whether video blocks may show YouTube and Vimeo videos. A server on a network with
    /// no route out sets it to false: only uploaded videos are offered, addresses of those sites are refused, and the
    /// videos of that kind that pages already hold are not shown.
    /// </summary>
    public bool AllowExternalVideos { get; set; } = true;

    public long MaxFileBytes => MaxFileMegabytes * 1024L * 1024L;

    public long MaxVideoBytes => MaxVideoMegabytes * 1024L * 1024L;
}

/// <summary>A block to add after <see cref="AfterBlockId"/> (first when null).</summary>
public sealed record NewBlock(Guid? AfterBlockId, PageBlockKind Kind, string? Html = null, string? Text = null, int? Level = null, Guid? GuideId = null, string? VideoUrl = null, CalloutStyle? CalloutStyle = null, int? GuideVersion = null);

/// <summary>
/// What to change in a block; null leaves a field as it is. PAG-03: <see cref="GuideVersion"/> pins a guide block to
/// one of the guide's versions; 0 unpins it, so it shows the guide as it is now.
/// </summary>
public sealed record BlockChanges(string? Html = null, string? Text = null, int? Level = null, Guid? GuideId = null, string? VideoUrl = null, CalloutStyle? CalloutStyle = null, int? GuideVersion = null);

/// <summary>PAG-03: a version of a guide that a page can be pinned to.</summary>
public sealed record PinnableVersion(int Number, GuideVersionKind Kind, string? Name, DateTime CreatedUtc, string Title, bool Published);

/// <summary>
/// PAG-01: a page in the library, with what the person may do with it, its tags (LIB-04) and whether it is one of
/// their favourites (LIB-07).
/// </summary>
public sealed record PageListItem(Guid Id, string Title, Guid FolderId, Guid OwnerId, string OwnerName, DateTime CreatedUtc, DateTime UpdatedUtc)
{
    public AccessLevel Permission { get; init; } = AccessLevel.View;

    public IReadOnlyList<Library.TagView> Tags { get; init; } = [];

    public bool IsFavourite { get; init; }

    /// <summary>EDT-12 (ADR 0074): Draft, Published, In review or Archived.</summary>
    public GuideStatus Status { get; init; }
}

/// <summary>
/// ADR 0074: one page of the library's pages (LIB-01 paging, as for guides); <see cref="Next"/> where the next one
/// starts, when there is one and the order has cursors (NFR-03, ADR 0080). <see cref="Page"/> is 0 for a page found by
/// a cursor.
/// </summary>
public sealed record PageListPage(IReadOnlyList<PageListItem> Items, int Total, int Page, int PageSize, LibraryCursor? Next = null)
{
    public int PageCount => Total == 0 ? 1 : (Total + PageSize - 1) / PageSize;
}

/// <summary>The outcome of a page command, with the block it changed and the page's blocks in order.</summary>
public sealed record PageResult(StepOutcome Outcome, string? Error = null, PageBlock? Block = null, IReadOnlyList<PageBlock>? Blocks = null, byte[]? PageRowVersion = null)
{
    public static PageResult NotFound { get; } = new(StepOutcome.NotFound);

    public static PageResult Invalid(string error) => new(StepOutcome.Invalid, error);

    public static PageResult Conflict(string error) => new(StepOutcome.Conflict, error);
}

/// <summary>
/// PAG-01 to PAG-05 (ADR 0059): pages and their blocks. Every command checks the person's level on the page again and
/// only touches blocks of that page. Rich text is sanitised (SEC-14); a guide block names a guide of the same
/// workspace that the person can see; a video block keeps only a YouTube or Vimeo video's ID, or an uploaded MP4;
/// images are decoded and encoded again; other files are kept as they are and only ever offered for download.
/// </summary>
public sealed class PageService(
    NabuDbContext db,
    RichTextSanitizer sanitizer,
    FolderService folders,
    IPermissionService permissions,
    ContentStore content,
    IImageProcessor images,
    GuideReaders readers,
    IDomainEvents events,
    IOptions<PageOptions> options,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<PageService> logger,
    ApprovalPolicy approvals,
    PageVersionService versions,
    Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopes,
    FullTextSearch fullText,
    Nabu.Core.Jobs.IJobQueue jobs)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// PAG-01 and PAG-05: makes a page in <paramref name="folderId"/> (the person's own space when null), started from
    /// <paramref name="template"/>, in the person's language.
    /// </summary>
    public async Task<OperationResult<Page>> CreateAsync(Guid workspaceId, Guid ownerId, WorkspaceRole role, string? title, Guid? folderId, string? template, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanRecord(role))
        {
            return OperationResult<Page>.Fail(l["Viewers cannot create pages."]);
        }

        if (folderId is { } target && !(await db.Folders.AnyAsync(f => f.Id == target && f.WorkspaceId == workspaceId && f.DeletedUtc == null, cancellationToken)
            && await permissions.CanCreateInAsync(ownerId, target, cancellationToken)))
        {
            return OperationResult<Page>.Fail(l["You cannot add pages to this folder."]);
        }

        // PAG-05 (ADR 0074): a built-in template by its key, or one of the workspace's own by its ID.
        var chosen = PageTemplates.Find(template, l);
        WorkspacePageTemplate? own = null;
        PageSnapshot? snapshot = null;
        if (chosen is null && Guid.TryParse(template, out var templateId))
        {
            own = await db.WorkspacePageTemplates.AsNoTracking().SingleOrDefaultAsync(t => t.Id == templateId && t.WorkspaceId == workspaceId, cancellationToken);
            snapshot = PageSnapshot.FromJson(own?.Content);
        }

        if (chosen is null && snapshot is null)
        {
            return OperationResult<Page>.Fail(l["Choose one of the page templates."]);
        }

        var name = !string.IsNullOrWhiteSpace(title) ? title
            : own is not null ? own.Name
            : chosen!.Key == PageTemplates.Blank ? l["Untitled page"].Value : chosen.Name;
        if (CleanTitle(name) is not { } clean)
        {
            return OperationResult<Page>.Fail(l["Enter a title of up to {0} characters.", Page.TitleMaxLength]);
        }

        var now = Now;
        var page = new Page
        {
            WorkspaceId = workspaceId,
            OwnerId = ownerId,
            FolderId = folderId ?? await folders.EnsurePersonalFolderAsync(workspaceId, ownerId, cancellationToken),
            Title = clean,
            // L10N-03: written in its author's language.
            Language = Nabu.Core.Guides.GuideLanguages.For(await db.Users.Where(u => u.Id == ownerId).Select(u => u.Culture).SingleOrDefaultAsync(cancellationToken)),
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        db.Pages.Add(page);
        if (snapshot is not null)
        {
            db.PageBlocks.AddRange(new PageSnapshot(snapshot.Title, await UsableBlocksAsync(snapshot, workspaceId, ownerId, cancellationToken)).ToBlocks(page.Id, now));
        }

        var order = 0;
        foreach (var block in chosen?.Blocks ?? [])
        {
            var text = sanitizer.Sanitize($"<p>{System.Net.WebUtility.HtmlEncode(block.Text)}</p>");
            db.PageBlocks.Add(new PageBlock
            {
                PageId = page.Id,
                SortOrder = order++,
                Kind = block.Kind,
                Html = block.Kind == PageBlockKind.Text ? text.Html : string.Empty,
                Text = block.Kind == PageBlockKind.Text ? text.Text : block.Text,
                Level = block.Level,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        events.Raise(new PageCreated(page.Id, page.Title, chosen?.Key ?? "workspace") { WorkspaceId = workspaceId, ActorUserId = ownerId });
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Page {PageId} created from template {Template} in workspace {WorkspaceId} by {UserId}.", page.Id, chosen?.Key ?? own!.Id.ToString(), workspaceId, ownerId);
        return OperationResult<Page>.Ok(page);
    }

    /// <summary>
    /// PAG-05 (ADR 0074): the blocks of a workspace template that a new page of this person starts with. A guide they
    /// cannot see is left out (a template never shows a guide to someone it is not shared with), a pin to a version
    /// they may not read shows the guide as it is now, and YouTube and Vimeo videos are left out on a server that shows
    /// uploaded videos only (PAG-02).
    /// </summary>
    private async Task<IReadOnlyList<PageSnapshotBlock>> UsableBlocksAsync(PageSnapshot snapshot, Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        var usable = new List<PageSnapshotBlock>();
        foreach (var block in snapshot.Blocks)
        {
            switch (block.Kind)
            {
                case PageBlockKind.Guide when block.GuideId is { } guideId:
                    var pinnable = await PinnableVersionsAsync(workspaceId, userId, guideId, cancellationToken);
                    if (pinnable is null)
                    {
                        continue;
                    }

                    usable.Add(block.GuideVersionNumber is { } pinned && !pinnable.Any(v => v.Number == pinned) ? block with { GuideVersionNumber = null } : block);
                    break;
                case PageBlockKind.Guide:
                    break;
                case PageBlockKind.Video when block.VideoProvider is not VideoProvider.Upload && !options.Value.AllowExternalVideos:
                    break;
                default:
                    usable.Add(block);
                    break;
            }
        }

        return usable;
    }

    /// <summary>The most pages the library lists at once.</summary>
    public const int ListLimit = 100;

    /// <summary>How many pages the library shows at a time, above its guides.</summary>
    public const int DefaultPageSize = 20;

    /// <summary>
    /// PAG-01 and ADR 0074: the pages the person can see for a view of the library (LIB-03 to LIB-07), as for guides: in
    /// the folder (and below it when searching or filtering), matching the search in their words (ADR 0080), with the tag, of the
    /// owner, last updated in the date range, the person's favourites, in the view's order, a page of them at a time.
    /// Pages have no app, so a view filtered by one lists none; the status filter applies to them as to guides (ADR 0074),
    /// and a page in a folder that requires approvals of which no version was approved yet is listed only for the people
    /// who can edit it (COL-04). A search matches the words of the version the person reads (ADR 0058, amended
    /// 2026-12-10): the published one for a reader of a page in such a folder, the page as it is for its editors.
    /// </summary>
    public async Task<PageListPage> ListAsync(Guid workspaceId, Guid userId, WorkspaceRole role, LibraryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var pageSize = Math.Clamp(query.PageSize, 1, ListLimit);
        var number = Math.Max(1, query.Page);
        if (!string.IsNullOrEmpty(query.Domain))
        {
            return new PageListPage([], 0, number, pageSize);
        }

        var (pages, reading) = await WithoutUnpublishedAsync(permissions.VisiblePages(workspaceId, userId, role), workspaceId, userId, role, cancellationToken);
        pages = query.Status switch
        {
            StatusFilter.Draft => pages.Where(p => p.Status == GuideStatus.Draft),
            StatusFilter.InReview => pages.Where(p => p.Status == GuideStatus.InReview),
            StatusFilter.Published => pages.Where(p => p.Status == GuideStatus.Published),
            StatusFilter.Archived => pages.Where(p => p.Status == GuideStatus.Archived),
            StatusFilter.All => pages,
            _ => pages.Where(p => p.Status != GuideStatus.Archived),
        };
        if (query.FolderId is { } folderId)
        {
            if (query.IsFiltered)
            {
                var path = await db.Folders.AsNoTracking().Where(f => f.Id == folderId).Select(f => f.Path).SingleOrDefaultAsync(cancellationToken) ?? "-";
                pages = pages.Where(p => db.Folders.Any(f => f.Id == p.FolderId && f.Path.StartsWith(path)));
            }
            else
            {
                pages = pages.Where(p => p.FolderId == folderId);
            }
        }

        // LIB-02 and NFR-03 (ADR 0080): a page matches when every word starts a word of its title or of its blocks' text.
        pages = await MatchAsync(pages, SearchTerms.Parse(query.Search), reading, cancellationToken);

        if (query.OwnerId is { } ownerId)
        {
            pages = pages.Where(p => p.OwnerId == ownerId);
        }

        if (query.TagId is { } tagId)
        {
            pages = pages.Where(p => db.ItemTags.Any(it => it.TagId == tagId && it.ItemType == ItemType.Page && it.ItemId == p.Id));
        }

        if (query.FavouritesOnly)
        {
            pages = pages.Where(p => db.Favourites.Any(f => f.UserId == userId && f.ItemType == ItemType.Page && f.ItemId == p.Id));
        }

        if (query.UpdatedFromUtc is { } from)
        {
            pages = pages.Where(p => p.UpdatedUtc >= from);
        }

        if (query.UpdatedBeforeUtc is { } before)
        {
            pages = pages.Where(p => p.UpdatedUtc < before);
        }

        var total = await pages.CountAsync(cancellationToken);

        // NFR-03 (ADR 0080): keyset paging, as for guides.
        var keyset = LibraryCursor.Supports(query.Sort);
        var after = keyset && query.After is { } cursor && cursor.Sort == query.Sort ? cursor : null;
        if (after is not null)
        {
            pages = after.Filter(pages);
        }

        var rows = from p in pages
                   join u in db.Users on p.OwnerId equals u.Id
                   select new { Page = p, Owner = u.DisplayName };
        rows = query.Sort switch
        {
            LibrarySort.Oldest => rows.OrderBy(r => r.Page.UpdatedUtc).ThenBy(r => r.Page.Id),
            LibrarySort.Name => rows.OrderBy(r => r.Page.Title).ThenBy(r => r.Page.Id),
            LibrarySort.NameDescending => rows.OrderByDescending(r => r.Page.Title).ThenBy(r => r.Page.Id),
            LibrarySort.Created => rows.OrderByDescending(r => r.Page.CreatedUtc).ThenBy(r => r.Page.Id),
            LibrarySort.CreatedOldest => rows.OrderBy(r => r.Page.CreatedUtc).ThenBy(r => r.Page.Id),

            // LIB-06 (ADR 0074): pages by their readings, as guides.
            LibrarySort.MostViewed => rows
                .OrderByDescending(r => db.PageViewTotals.Where(t => t.PageId == r.Page.Id).Select(t => t.Views).FirstOrDefault())
                .ThenByDescending(r => r.Page.UpdatedUtc).ThenBy(r => r.Page.Id),
            _ => rows.OrderByDescending(r => r.Page.UpdatedUtc).ThenBy(r => r.Page.Id),
        };

        var found = await rows.Skip(after is null ? (number - 1) * pageSize : 0).Take(pageSize + 1)
            .Select(r => new PageListItem(r.Page.Id, r.Page.Title, r.Page.FolderId, r.Page.OwnerId, r.Owner, r.Page.CreatedUtc, r.Page.UpdatedUtc) { Status = r.Page.Status })
            .ToListAsync(cancellationToken);
        LibraryCursor? next = null;
        if (found.Count > pageSize)
        {
            found.RemoveAt(pageSize);
            var last = found[^1];
            next = keyset ? LibraryCursor.After(query.Sort, last.Id, last.Title, last.UpdatedUtc, last.CreatedUtc) : null;
        }

        var ids = found.Select(p => p.Id).ToList();
        var tags = await db.ItemTags.AsNoTracking()
            .Where(it => it.ItemType == ItemType.Page && ids.Contains(it.ItemId))
            .Join(db.Tags.AsNoTracking(), it => it.TagId, t => t.Id, (it, t) => new { it.ItemId, t.Id, t.Name, t.Colour })
            .ToListAsync(cancellationToken);
        var favourites = (await db.Favourites.AsNoTracking()
            .Where(f => f.UserId == userId && f.ItemType == ItemType.Page && ids.Contains(f.ItemId))
            .Select(f => f.ItemId)
            .ToListAsync(cancellationToken)).ToHashSet();
        var levels = new Dictionary<Guid, AccessLevel>(found.Count);
        foreach (var item in found)
        {
            levels[item.Id] = await permissions.GetLevelAsync(userId, ItemRef.Page(item.Id), cancellationToken);
        }

        // COL-04 (ADR 0074, as the guides' library): readers of a page whose folder requires approvals see the title and
        // date of its published version.
        var required = await approvals.RequiredForFoldersAsync([.. found.Select(p => p.FolderId).Distinct()], cancellationToken);
        var pinned = found.Where(p => required.GetValueOrDefault(p.FolderId) > 0 && levels[p.Id] < AccessLevel.Edit).Select(p => p.Id).ToList();
        var published = pinned.Count == 0
            ? []
            : await (from p in db.Pages.AsNoTracking()
                     join v in db.PageVersions.AsNoTracking() on p.Id equals v.PageId
                     where pinned.Contains(p.Id) && v.Number == p.PublishedVersionNumber
                     select new { p.Id, v.Title, Published = p.PublishedUtc ?? v.CreatedUtc })
                .ToDictionaryAsync(p => p.Id, cancellationToken);
        var items = new List<PageListItem>(found.Count);
        foreach (var item in found)
        {
            var version = published.GetValueOrDefault(item.Id);
            items.Add(item with
            {
                Title = version?.Title ?? item.Title,
                UpdatedUtc = version?.Published ?? item.UpdatedUtc,
                Permission = levels[item.Id],
                Tags = [.. tags.Where(t => t.ItemId == item.Id).Select(t => new Library.TagView(t.Id, t.Name, Colour: t.Colour)).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)],
                IsFavourite = favourites.Contains(item.Id),
            });
        }

        return new PageListPage(items, total, after is null ? number : 0, pageSize, next);
    }

    /// <summary>
    /// For each of the <see cref="SearchTerms.MaxTerms"/> terms a search may have: the SQL that makes a temporary table,
    /// fills it with the pages matching the term, and reads it, as <see cref="GuideLibrary"/> does for guides (ADR 0070).
    /// The names are fixed, never from the request, and differ from the guides' so both lists can search in one request.
    /// </summary>
    private static readonly (string Create, string Fill, string Read)[] TermTables = [.. Enumerable.Range(0, SearchTerms.MaxTerms).Select(i =>
    {
        var table = "#nabu_page_search_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (
            $"DROP TABLE IF EXISTS {table}; CREATE TABLE {table} ([Id] uniqueidentifier NOT NULL PRIMARY KEY);",
            $"""
            INSERT INTO {table} ([Id])
            SELECT [KEY] FROM CONTAINSTABLE([{SearchTextTriggers.PageTable}], [SearchText], @condition)
            OPTION (RECOMPILE);
            """,
            $"SELECT [Id] AS [Value] FROM {table}");
    })];

    /// <summary>COL-04 (ADR 0058, amended 2026-12-10): as <see cref="TermTables"/>, from the published versions' words.</summary>
    private static readonly (string Create, string Fill, string Read)[] PublishedTermTables = [.. Enumerable.Range(0, SearchTerms.MaxTerms).Select(i =>
    {
        var table = "#nabu_page_search_published_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (
            $"DROP TABLE IF EXISTS {table}; CREATE TABLE {table} ([Id] uniqueidentifier NOT NULL PRIMARY KEY);",
            $"""
            INSERT INTO {table} ([Id])
            SELECT [KEY] FROM CONTAINSTABLE([{SearchTextTriggers.PagePublishedTable}], [SearchText], @condition)
            OPTION (RECOMPILE);
            """,
            $"SELECT [Id] AS [Value] FROM {table}");
    })];

    /// <summary>
    /// LIB-02 (ADR 0080): the pages with every term at the start of a word of their title or of a block's text (headings,
    /// rich text, callouts, captions, alternative text, file names), from the full-text index of <c>PageSearchTexts</c>
    /// when there is one, each term looked up once into a temporary table; with <c>LIKE</c> otherwise (ADR 0014).
    /// COL-04: where some pages are read in their published version (<paramref name="pinned"/>), those are matched
    /// against its words (<c>PagePublishedSearchTexts</c>), in SQL, as guides are.
    /// </summary>
    private async Task<IQueryable<Page>> MatchAsync(IQueryable<Page> pages, IReadOnlyList<string> terms, PinnedReading? pinned, CancellationToken cancellationToken)
    {
        if (terms.Count == 0)
        {
            return pages;
        }

        if (await fullText.IsAvailableAsync(db, cancellationToken))
        {
            try
            {
                // Temporary tables last as long as the connection: it stays open until the request's context is disposed.
                await db.Database.OpenConnectionAsync(cancellationToken);
                var matched = pages;
                for (var i = 0; i < terms.Count; i++)
                {
                    var condition = SearchTerms.ToPrefixCondition(terms[i]);
                    var (create, fill, read) = TermTables[i];
                    await db.Database.ExecuteSqlRawAsync(create, cancellationToken);
                    await db.Database.ExecuteSqlRawAsync(fill, [new Microsoft.Data.SqlClient.SqlParameter("@condition", condition)], cancellationToken);
                    var matching = db.Database.SqlQueryRaw<Guid>(read);
                    if (pinned is null)
                    {
                        matched = matched.Where(p => matching.Contains(p.Id));
                        continue;
                    }

                    var (createPublished, fillPublished, readPublished) = PublishedTermTables[i];
                    await db.Database.ExecuteSqlRawAsync(createPublished, cancellationToken);
                    await db.Database.ExecuteSqlRawAsync(fillPublished, [new Microsoft.Data.SqlClient.SqlParameter("@condition", condition)], cancellationToken);
                    var published = db.Database.SqlQueryRaw<Guid>(readPublished);
                    var (held, editable) = (pinned.Folders, pinned.Editable);
                    matched = matched.Where(p => (matching.Contains(p.Id) && (!held.Contains(p.FolderId) || editable.Contains(p.Id)))
                        || (published.Contains(p.Id) && held.Contains(p.FolderId) && !editable.Contains(p.Id)));
                }

                return matched;
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (FullTextSearch.IsUnavailableError(ex))
            {
                fullText.MarkUnavailable(ex);
            }
        }

        foreach (var term in terms)
        {
            var pattern = SearchTerms.ToLikePattern(term);
            if (pinned is null)
            {
                pages = pages.Where(p => EF.Functions.Like(p.Title, pattern, "\\")
                    || db.PageBlocks.Any(b => b.PageId == p.Id && (EF.Functions.Like(b.Text, pattern, "\\") || EF.Functions.Like(b.FileName!, pattern, "\\"))));
                continue;
            }

            // COL-04: as with Full-Text Search, against the words of the version the person reads.
            var published = db.Database.SqlQuery<Guid>($"SELECT [PageId] AS [Value] FROM [PagePublishedSearchTexts] WHERE [SearchText] LIKE {pattern} ESCAPE N'\\'");
            var (held, editable) = (pinned.Folders, pinned.Editable);
            pages = pages.Where(p =>
                ((EF.Functions.Like(p.Title, pattern, "\\")
                        || db.PageBlocks.Any(b => b.PageId == p.Id && (EF.Functions.Like(b.Text, pattern, "\\") || EF.Functions.Like(b.FileName!, pattern, "\\"))))
                    && (!held.Contains(p.FolderId) || editable.Contains(p.Id)))
                || (published.Contains(p.Id) && held.Contains(p.FolderId) && !editable.Contains(p.Id)));
        }

        return pages;
    }

    /// <summary>
    /// COL-04 (ADR 0074, as for guides): leaves out the pages in folders that require approvals of which no version was
    /// approved yet, unless the person can edit them. Such folders and pages are few: they are found first, and each
    /// such page's level is checked, so nothing is held back in SQL when there are none. Also answers who reads which
    /// version, for search (<see cref="PinnedReading"/>): null when the person reads every page as it is.
    /// </summary>
    private async Task<(IQueryable<Page> Pages, PinnedReading? Pinned)> WithoutUnpublishedAsync(IQueryable<Page> pages, Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        if (role >= WorkspaceRole.Admin)
        {
            return (pages, null);
        }

        var held = await PinnedReading.FoldersAsync(db, workspaceId, cancellationToken);
        if (held.Count == 0)
        {
            return (pages, null);
        }

        var pinned = new PinnedReading(held, permissions.EditablePageIds(workspaceId, userId, role));

        var waiting = await pages.Where(p => p.PublishedVersionNumber == null && held.Contains(p.FolderId)).Select(p => p.Id).ToListAsync(cancellationToken);
        var hidden = new List<Guid>();
        foreach (var id in waiting)
        {
            if (await permissions.GetLevelAsync(userId, ItemRef.Page(id), cancellationToken) < AccessLevel.Edit)
            {
                hidden.Add(id);
            }
        }

        return (hidden.Count == 0 ? pages : pages.Where(p => !hidden.Contains(p.Id)), pinned);
    }

    /// <summary>LIB-04 and LIB-07 (ADR 0074): the page's tags, by name, and whether it is one of the person's favourites.</summary>
    public async Task<(IReadOnlyList<Library.TagView> Tags, bool Favourite)> TagsAndFavouriteAsync(PageAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var pageId = access.Page.Id;
        var tags = await db.ItemTags.AsNoTracking()
            .Where(it => it.ItemType == ItemType.Page && it.ItemId == pageId)
            .Join(db.Tags.AsNoTracking(), it => it.TagId, t => t.Id, (it, t) => new Library.TagView(t.Id, t.Name, 0, t.Colour, 0))
            .ToListAsync(cancellationToken);
        var favourite = await db.Favourites.AnyAsync(f => f.UserId == access.UserId && f.ItemType == ItemType.Page && f.ItemId == pageId, cancellationToken);
        return ([.. tags.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)], favourite);
    }

    /// <summary>The page's blocks, in order.</summary>
    public async Task<IReadOnlyList<PageBlock>> BlocksAsync(Guid pageId, CancellationToken cancellationToken) =>
        await db.PageBlocks.AsNoTracking()
            .Where(b => b.PageId == pageId)
            .OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedUtc)
            .ToListAsync(cancellationToken);

    public Task<PageResult> RenameAsync(PageAccess access, string? title, byte[] rowVersion, CancellationToken cancellationToken) =>
        UpdateAsync(access, title, null, rowVersion, cancellationToken);

    /// <summary>
    /// Renames the page and changes its status (each when given). EDT-12 and COL-04 (ADR 0074, as for guides): in a
    /// folder that requires approvals a review publishes a page and puts it in review, and going back to Draft takes the
    /// published version away from its readers; elsewhere, publishing keeps a version of the page as it is.
    /// </summary>
    public async Task<PageResult> UpdateAsync(PageAccess access, string? title, GuideStatus? status, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return PageResult.Invalid(l["You cannot edit this page."]);
        }

        var page = access.Page;
        var clean = title is null ? page.Title : CleanTitle(title);
        if (clean is null)
        {
            return PageResult.Invalid(l["Enter a title of up to {0} characters.", Page.TitleMaxLength]);
        }

        var previousStatus = page.Status;
        var publish = false;
        if (status is { } newStatus && newStatus != page.Status)
        {
            if (!Enum.IsDefined(newStatus))
            {
                return PageResult.Invalid(l["Unknown status."]);
            }

            if (await approvals.RequiredForFolderAsync(page.FolderId, cancellationToken) > 0)
            {
                if (newStatus is GuideStatus.Published or GuideStatus.InReview)
                {
                    return PageResult.Invalid(l["This page's folder requires approvals: send the page for review to publish it."]);
                }

                if (newStatus == GuideStatus.Draft)
                {
                    page.PublishedVersionNumber = null;
                    page.PublishedUtc = null;
                }
            }
            else if (newStatus == GuideStatus.Published)
            {
                publish = true;
                page.PublishedUtc = Now;
            }

            page.Status = newStatus;
        }

        if (!string.Equals(page.Title, clean, StringComparison.Ordinal))
        {
            events.Raise(new PageUpdated(page.Id, clean, ["title"]) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId });
        }

        if (page.Status != previousStatus)
        {
            events.Raise(new PageStatusChanged(page.Id, clean, previousStatus.ToString(), page.Status.ToString()) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId });
        }

        page.Title = clean;
        page.UpdatedUtc = Now;
        db.Entry(page).Property(p => p.RowVersion).OriginalValue = rowVersion;

        // EDT-12: a page without versions keeps how it was before this first change.
        await versions.EnsureBaselineAsync(page.Id, scopes, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PageResult.Conflict(l["Someone else changed this page in the meantime."]);
        }

        if (publish)
        {
            // EDT-12 (ADR 0074): publishing keeps the page as it was published.
            var version = await versions.CreateAsync(page.Id, GuideVersionKind.Published, null, access.UserId, cancellationToken);
            events.Raise(new PagePublished(page.Id, page.Title, version?.Number) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId });
            await db.SaveChangesAsync(cancellationToken);
        }

        return new PageResult(StepOutcome.Saved, PageRowVersion: page.RowVersion);
    }

    public async Task<PageResult> AddBlockAsync(PageAccess access, NewBlock request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(request);
        if (!access.CanEdit)
        {
            return PageResult.Invalid(l["You cannot edit this page."]);
        }

        if (!Enum.IsDefined(request.Kind))
        {
            return PageResult.Invalid(l["Unknown kind of block."]);
        }

        var pageId = access.Page.Id;
        var blocks = await db.PageBlocks.Where(b => b.PageId == pageId).OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedUtc).ToListAsync(cancellationToken);
        if (blocks.Count >= Page.MaxBlocks)
        {
            return PageResult.Invalid(l["A page has at most {0} blocks.", Page.MaxBlocks]);
        }

        var index = 0;
        if (request.AfterBlockId is { } after)
        {
            var at = blocks.FindIndex(b => b.Id == after);
            if (at < 0)
            {
                return PageResult.NotFound;
            }

            index = at + 1;
        }

        var now = Now;
        var block = new PageBlock { PageId = pageId, Kind = request.Kind, CreatedUtc = now, UpdatedUtc = now };
        if (request.Kind == PageBlockKind.Heading)
        {
            block.Level = 2;
            block.Text = l["Heading"];
        }

        if (await ApplyAsync(access, block, new BlockChanges(request.Html, request.Text, request.Level, request.GuideId, request.VideoUrl, request.CalloutStyle, request.GuideVersion), isNew: true, cancellationToken) is { } error)
        {
            return PageResult.Invalid(error);
        }

        blocks.Insert(index, block);
        for (var i = 0; i < blocks.Count; i++)
        {
            blocks[i].SortOrder = i;
        }

        db.PageBlocks.Add(block);
        return await SaveAsync(access, block, cancellationToken);
    }

    public async Task<PageResult> UpdateBlockAsync(PageAccess access, Guid blockId, byte[] rowVersion, BlockChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(changes);
        if (!access.CanEdit)
        {
            return PageResult.Invalid(l["You cannot edit this page."]);
        }

        var block = await db.PageBlocks.SingleOrDefaultAsync(b => b.Id == blockId && b.PageId == access.Page.Id, cancellationToken);
        if (block is null)
        {
            return PageResult.NotFound;
        }

        db.Entry(block).Property(b => b.RowVersion).OriginalValue = rowVersion;
        if (await ApplyAsync(access, block, changes, isNew: false, cancellationToken) is { } error)
        {
            db.ChangeTracker.Clear();
            return PageResult.Invalid(error);
        }

        block.UpdatedUtc = Now;
        return await SaveAsync(access, block, cancellationToken);
    }

    public async Task<PageResult> DeleteBlockAsync(PageAccess access, Guid blockId, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return PageResult.Invalid(l["You cannot edit this page."]);
        }

        var block = await db.PageBlocks.SingleOrDefaultAsync(b => b.Id == blockId && b.PageId == access.Page.Id, cancellationToken);
        if (block is null)
        {
            return PageResult.NotFound;
        }

        // A file the block showed stays until the storage clean-up finds nothing shows it (ADR 0027).
        db.Entry(block).Property(b => b.RowVersion).OriginalValue = rowVersion;
        db.PageBlocks.Remove(block);
        return await SaveAsync(access, null, cancellationToken);
    }

    /// <summary>Puts the blocks in the order of <paramref name="blockIds"/>, which must list every block once.</summary>
    public async Task<PageResult> ReorderAsync(PageAccess access, IReadOnlyList<Guid> blockIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(blockIds);
        if (!access.CanEdit)
        {
            return PageResult.Invalid(l["You cannot edit this page."]);
        }

        var blocks = await db.PageBlocks.Where(b => b.PageId == access.Page.Id).ToListAsync(cancellationToken);
        if (blockIds.Count != blocks.Count || blockIds.Distinct().Count() != blocks.Count || blocks.Any(b => !blockIds.Contains(b.Id)))
        {
            return PageResult.Conflict(l["The page's blocks changed in the meantime. Reload to see them."]);
        }

        for (var i = 0; i < blockIds.Count; i++)
        {
            blocks.Single(b => b.Id == blockIds[i]).SortOrder = i;
        }

        return await SaveAsync(access, null, cancellationToken);
    }

    /// <summary>
    /// PAG-02: the file of an image, file or video block. Images are decoded and encoded again (no metadata, no
    /// surprises); videos must be MP4; any other file is kept as it is and only ever offered for download.
    /// </summary>
    public async Task<PageResult> UploadAsync(PageAccess access, Guid blockId, byte[] rowVersion, Stream data, long length, string? fileName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(data);
        if (!access.CanEdit)
        {
            return PageResult.Invalid(l["You cannot edit this page."]);
        }

        var block = await db.PageBlocks.SingleOrDefaultAsync(b => b.Id == blockId && b.PageId == access.Page.Id, cancellationToken);
        if (block is null)
        {
            return PageResult.NotFound;
        }

        var limits = options.Value;
        var name = CleanFileName(fileName);
        switch (block.Kind)
        {
            case PageBlockKind.Image:
            {
                ProcessedImage image;
                try
                {
                    image = await images.ProcessAsync(data, new ImageProcessingOptions { Quality = 90 }, cancellationToken);
                }
                catch (InvalidImageException)
                {
                    return PageResult.Invalid(l["The file is not an image Nabu can read (PNG, JPEG or WebP)."]);
                }

                block.FileKey = await content.StoreAsync(image.Data, "webp", cancellationToken);
                block.ContentType = "image/webp";
                block.FileSize = image.Data.Length;
                (block.Width, block.Height) = (image.Width, image.Height);

                // GEN-07 and PAG-02 (ADR 0080): its smaller copies are made in the background, saved with the block.
                jobs.Enqueue(new RenderPageImagesJob(access.Page.Id), workspaceId: access.Page.WorkspaceId);
                break;
            }

            case PageBlockKind.Video:
            {
                if (length > limits.MaxVideoBytes)
                {
                    return PageResult.Invalid(l["A video can be at most {0} MB.", limits.MaxVideoMegabytes]);
                }

                var bytes = await ReadAsync(data, limits.MaxVideoBytes, cancellationToken);
                if (bytes is null || !IsMp4(bytes))
                {
                    return PageResult.Invalid(bytes is null ? l["A video can be at most {0} MB.", limits.MaxVideoMegabytes] : l["Upload the video as an MP4 file."]);
                }

                block.FileKey = await content.StoreAsync(bytes, "mp4", cancellationToken);
                block.ContentType = "video/mp4";
                block.FileSize = bytes.Length;
                block.VideoProvider = VideoProvider.Upload;
                block.VideoId = null;
                break;
            }

            case PageBlockKind.File:
            {
                if (length > limits.MaxFileBytes)
                {
                    return PageResult.Invalid(l["A file can be at most {0} MB.", limits.MaxFileMegabytes]);
                }

                var bytes = await ReadAsync(data, limits.MaxFileBytes, cancellationToken);
                if (bytes is null)
                {
                    return PageResult.Invalid(l["A file can be at most {0} MB.", limits.MaxFileMegabytes]);
                }

                block.FileKey = await content.StoreAsync(bytes, "bin", cancellationToken);
                block.ContentType = "application/octet-stream";
                block.FileSize = bytes.Length;
                block.FileName = name;
                break;
            }

            default:
                return PageResult.Invalid(l["Only image, file and video blocks take a file."]);
        }

        db.Entry(block).Property(b => b.RowVersion).OriginalValue = rowVersion;
        block.UpdatedUtc = Now;
        return await SaveAsync(access, block, cancellationToken);
    }

    /// <summary>Checks and applies <paramref name="changes"/> for the block's kind; an error message when they are not allowed.</summary>
    private async Task<string?> ApplyAsync(PageAccess access, PageBlock block, BlockChanges changes, bool isNew, CancellationToken cancellationToken)
    {
        switch (block.Kind)
        {
            case PageBlockKind.Heading:
                if (changes.Text is not null || isNew)
                {
                    var title = string.Join(' ', (changes.Text ?? block.Text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    if (title.Length == 0 || title.Length > PageBlock.HeadingMaxLength || title.Any(char.IsControl))
                    {
                        return l["Enter a heading of up to {0} characters.", PageBlock.HeadingMaxLength];
                    }

                    block.Text = title;
                }

                if (changes.Level is { } level)
                {
                    if (level is not (2 or 3))
                    {
                        return l["A heading is of level 2 or 3."];
                    }

                    block.Level = level;
                }

                break;

            case PageBlockKind.Text or PageBlockKind.Callout:
                if (changes.Html is not null || isNew)
                {
                    var html = changes.Html ?? string.Empty;
                    if (html.Length > PageBlock.TextMaxLength * 2)
                    {
                        return l["The text is too long."];
                    }

                    var text = sanitizer.Sanitize(html);
                    if (text.Text.Length > PageBlock.TextMaxLength)
                    {
                        return l["The text is too long."];
                    }

                    (block.Html, block.Text) = (text.Html, text.Text);
                }

                // PAG-01 (ADR 0074): a callout has one of the guides' four styles (EDT-07); a new one is a tip.
                if (block.Kind == PageBlockKind.Callout)
                {
                    if (changes.CalloutStyle is { } style && !Enum.IsDefined(style))
                    {
                        return l["Choose tip, note, warning or danger."];
                    }

                    block.CalloutStyle = changes.CalloutStyle ?? block.CalloutStyle ?? CalloutStyle.Tip;
                }

                break;

            case PageBlockKind.Guide:
                if (changes.GuideId is { } guideId)
                {
                    var guide = await db.Guides.AsNoTracking().Where(g => g.Id == guideId && g.WorkspaceId == access.Page.WorkspaceId && g.DeletedUtc == null).Select(g => g.Id).SingleOrDefaultAsync(cancellationToken);
                    if (guide == Guid.Empty || await permissions.GetLevelAsync(access.UserId, ItemRef.Guide(guideId), cancellationToken) < AccessLevel.View)
                    {
                        return l["Choose a guide of this workspace that you can see."];
                    }

                    // PAG-03: another guide is shown live until it is pinned to one of its own versions.
                    if (block.GuideId != guideId)
                    {
                        block.GuideVersionNumber = null;
                    }

                    block.GuideId = guideId;
                }
                else if (isNew)
                {
                    return l["Choose a guide of this workspace that you can see."];
                }

                // PAG-03 (ADR 0074): pinned to a version the person may pin, or live again (0).
                if (changes.GuideVersion is { } number)
                {
                    if (number == 0)
                    {
                        block.GuideVersionNumber = null;
                    }
                    else if (block.GuideId is { } pinned && (await PinnableVersionsAsync(access, pinned, cancellationToken)).Any(v => v.Number == number))
                    {
                        block.GuideVersionNumber = number;
                    }
                    else
                    {
                        return l["Choose a version of the guide that you can see."];
                    }
                }

                break;

            case PageBlockKind.Video:
                if (changes.VideoUrl is { Length: > 0 } address)
                {
                    // PAG-02 (ADR 0074): an air-gapped server offers uploaded videos only.
                    if (!options.Value.AllowExternalVideos)
                    {
                        return l["This server shows only uploaded videos. Upload an MP4 file."];
                    }

                    if (!VideoLinks.TryParse(address, out var provider, out var videoId))
                    {
                        return l["Paste the address of a YouTube or Vimeo video, or upload an MP4 file."];
                    }

                    (block.VideoProvider, block.VideoId, block.FileKey, block.ContentType, block.FileSize) = (provider, videoId, null, null, null);
                }

                break;
        }

        // A caption (videos and files) or the alternative text (images), on one line.
        if (block.Kind is PageBlockKind.Video or PageBlockKind.Image or PageBlockKind.File && changes.Text is { } caption)
        {
            var line = string.Join(' ', caption.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (line.Length > PageBlock.CaptionMaxLength)
            {
                return l["A caption can be at most {0} characters.", PageBlock.CaptionMaxLength];
            }

            block.Text = line;
        }

        return null;
    }

    /// <summary>
    /// PAG-03 (ADR 0074): the versions of a guide the person may pin a page to, newest first: any version for someone
    /// who can edit the guide (who sees its history), and only versions that were published to readers for someone who
    /// can only read it, so a page never shows them a version they could not read on the guide itself.
    /// </summary>
    public async Task<IReadOnlyList<PinnableVersion>> PinnableVersionsAsync(PageAccess access, Guid guideId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        return await PinnableVersionsAsync(access.Page.WorkspaceId, access.UserId, guideId, cancellationToken) ?? [];
    }

    /// <summary>As above; null when the guide is not one of the workspace's that the person can see.</summary>
    private async Task<IReadOnlyList<PinnableVersion>?> PinnableVersionsAsync(Guid workspaceId, Guid userId, Guid guideId, CancellationToken cancellationToken)
    {
        var guide = await db.Guides.AsNoTracking().SingleOrDefaultAsync(g => g.Id == guideId && g.WorkspaceId == workspaceId && g.DeletedUtc == null, cancellationToken);
        var level = guide is null ? AccessLevel.None : await permissions.GetLevelAsync(userId, ItemRef.Guide(guideId), cancellationToken);
        if (guide is null || level < AccessLevel.View)
        {
            return null;
        }

        var versions = await db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guideId)
            .OrderByDescending(v => v.Number)
            .Select(v => new { v.Number, v.Kind, v.Name, v.CreatedUtc, v.Title })
            .ToListAsync(cancellationToken);
        var published = await readers.PublishedNumbersAsync(guide, cancellationToken);
        return [.. versions
            .Where(v => level >= AccessLevel.Edit || published.Contains(v.Number))
            .Select(v => new PinnableVersion(v.Number, v.Kind, v.Name, v.CreatedUtc, v.Title, published.Contains(v.Number)))];
    }

    /// <summary>Saves the tracked changes and touches the page, so the library lists it as changed.</summary>
    private async Task<PageResult> SaveAsync(PageAccess access, PageBlock? block, CancellationToken cancellationToken)
    {
        // EDT-12 (ADR 0074): a page without versions keeps how it was before this first change, and every change pushes
        // its next automatic version back.
        var pageId = access.Page.Id;
        await versions.EnsureBaselineAsync(pageId, scopes, cancellationToken);
        events.Raise(new PageBlocksChanged(pageId) { WorkspaceId = access.Page.WorkspaceId, ActorUserId = access.UserId });
        try
        {
            await db.InTransactionAsync(
                async ct => await db.Pages.Where(p => p.Id == pageId).ExecuteUpdateAsync(set => set.SetProperty(p => p.UpdatedUtc, Now), ct),
                cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PageResult.Conflict(l["Someone else changed this block in the meantime."]);
        }

        // Every change touches the page, so the editor gets the page's new row version for its next rename.
        var pageVersion = await db.Pages.AsNoTracking().Where(p => p.Id == pageId).Select(p => p.RowVersion).SingleAsync(cancellationToken);
        return new PageResult(StepOutcome.Saved, Block: block, Blocks: await BlocksAsync(pageId, cancellationToken), PageRowVersion: pageVersion);
    }

    private static string? CleanTitle(string? title)
    {
        var line = string.Join(' ', (title ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length is 0 or > Page.TitleMaxLength || line.Any(char.IsControl) ? null : line;
    }

    /// <summary>A file name to offer for download: its last part, no control or path characters, at most 255 characters.</summary>
    public static string CleanFileName(string? name)
    {
        var last = Path.GetFileName((name ?? string.Empty).Replace('\\', '/'));
        var clean = new string([.. last.Where(c => !char.IsControl(c) && c is not ('"' or '/' or '\\' or ':' or '*' or '?' or '<' or '>' or '|'))]).Trim().Trim('.');
        if (clean.Length == 0)
        {
            clean = "file";
        }

        return clean.Length <= PageBlock.FileNameMaxLength ? clean : clean[^PageBlock.FileNameMaxLength..];
    }

    /// <summary>Reads at most <paramref name="limit"/> bytes; null when there are more.</summary>
    private static async Task<byte[]?> ReadAsync(Stream data, long limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await data.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>An ISO base media file (MP4): an <c>ftyp</c> box first.</summary>
    public static bool IsMp4(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p';
}
