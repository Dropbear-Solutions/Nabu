using System.Globalization;
using System.Linq.Expressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Guides;

/// <summary>LIB-01 and LIB-06: the order of the library. Stored nowhere; the names are the query string's values.</summary>
public enum LibrarySort
{
    /// <summary>Most recently changed first (the default).</summary>
    Newest = 0,

    /// <summary>Least recently changed first.</summary>
    Oldest = 1,

    /// <summary>By title, A to Z.</summary>
    Name = 2,

    /// <summary>By title, Z to A.</summary>
    NameDescending = 3,

    /// <summary>Most recently made first.</summary>
    Created = 4,

    /// <summary>Least recently made first.</summary>
    CreatedOldest = 5,

    /// <summary>LIB-06 and ANL-01 (ADR 0063): read most often first, then the most recently changed.</summary>
    MostViewed = 6,
}

/// <summary>LIB-05 and LIB-10: which statuses the library shows. Archived guides are left out unless asked for.</summary>
public enum StatusFilter
{
    /// <summary>Everything but Archived (the default).</summary>
    Active = 0,
    Draft = 1,
    InReview = 2,
    Published = 3,
    Archived = 4,
    All = 5,
}

/// <summary>
/// What the library should show. <see cref="FolderId"/> shows the guides in that folder, and when searching or
/// filtering the guides anywhere below it (LIB-03); <see cref="FavouritesOnly"/> the person's favourites (LIB-07); the
/// rest are LIB-05's filters (the date range is when a guide was last updated, from inclusive, before exclusive),
/// LIB-06's order and the page: by its number, or (NFR-03, ADR 0080) the items after <see cref="After"/>.
/// </summary>
public sealed record LibraryQuery(
    string? Search = null,
    LibrarySort Sort = LibrarySort.Newest,
    int Page = 1,
    int PageSize = GuideLibrary.DefaultPageSize,
    Guid? FolderId = null,
    bool FavouritesOnly = false,
    Guid? OwnerId = null,
    string? Domain = null,
    Guid? TagId = null,
    StatusFilter Status = StatusFilter.Active,
    DateTime? UpdatedFromUtc = null,
    DateTime? UpdatedBeforeUtc = null,
    GuideSite? Site = null,
    LibraryCursor? After = null,
    string? App = null)
{
    /// <summary>Whether anything narrows the list beyond the folder and the view.</summary>
    public bool IsFiltered => !string.IsNullOrWhiteSpace(Search) || OwnerId is not null || !string.IsNullOrEmpty(Domain)
        || TagId is not null || Status != StatusFilter.Active || UpdatedFromUtc is not null || UpdatedBeforeUtc is not null
        || Site is not null || !string.IsNullOrEmpty(App);
}

/// <summary>One guide in the library, with what the person may do with it.</summary>
public sealed record LibraryItem(
    Guid Id,
    string Title,
    GuideStatus Status,
    string? SourceDomain,
    Guid OwnerId,
    string OwnerName,
    int StepCount,
    bool HasImage,
    DateTime UpdatedUtc,
    AccessLevel Permission,
    bool IsShared,
    DateTime CreatedUtc = default,
    Guid FolderId = default,
    bool IsFavourite = false,
    IReadOnlyList<Library.TagView>? Tags = null,
    bool ReadsPublishedVersion = false,
    bool OnPage = false,
    string? SourceApp = null);

/// <summary>
/// A page of the library. <see cref="Search"/> is the search as it was understood (empty for none); <see cref="Next"/>
/// where the next page starts, when there is one and the order has cursors (NFR-03, ADR 0080). <see cref="Page"/> is 0
/// for a page found by a cursor.
/// </summary>
public sealed record LibraryPage(IReadOnlyList<LibraryItem> Items, int Total, int Page, int PageSize, string Search, LibraryCursor? Next = null)
{
    public int PageCount => Total == 0 ? 1 : (Total + PageSize - 1) / PageSize;
}

/// <summary>LIB-05: the values the filters offer, from the guides the person can see.</summary>
public sealed record LibraryFilterOptions(
    IReadOnlyList<(Guid Id, string Name)> Owners,
    IReadOnlyList<string> Domains,
    IReadOnlyList<Library.TagView> Tags,
    IReadOnlyList<string>? Apps = null);

/// <summary>
/// LIB-01 and LIB-02: lists and searches the guides a person can see (the same rule as everywhere else,
/// <see cref="IPermissionService.VisibleGuides"/>). A guide matches a search when every word appears, as the start of a
/// word, in its title, its description or the text of any of its steps. SQL Server Full-Text Search answers when it
/// is available; otherwise the same rule is applied with <c>LIKE</c> (ADR 0014). COL-04 (ADR 0058, amended
/// 2026-12-10): the words are those of the version the person reads: a reader of a guide in a folder that requires
/// approvals reads its published version, so is matched against its words; people who can edit it, against the draft's.
/// </summary>
public sealed class GuideLibrary(NabuDbContext db, IPermissionService permissions, FullTextSearch fullText, Library.TagService tags, ApprovalPolicy approvals)
{
    public const int DefaultPageSize = 24;
    public const int MaxPageSize = 100;

    /// <summary>How many app or site names and owners the filters offer at most.</summary>
    public const int MaxFilterOptions = 100;

    public async Task<LibraryPage> ListAsync(Guid workspaceId, Guid userId, WorkspaceRole role, LibraryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var size = Math.Clamp(query.PageSize, 1, MaxPageSize);
        var number = Math.Max(query.Page, 1);
        var terms = SearchTerms.Parse(query.Search);
        var readable = await permissions.VisibleGuidesAsync(workspaceId, userId, role, cancellationToken);
        var (visible, pinned) = await WithoutUnpublishedAsync(await FilterAsync(readable, userId, query, cancellationToken), workspaceId, userId, role, cancellationToken);
        if (terms.Count > 0 && await fullText.IsAvailableAsync(db, cancellationToken))
        {
            try
            {
                return await PageAsync(await MatchFullTextAsync(visible, terms, pinned, cancellationToken), query.Sort, number, size, query.After, terms, query.Site?.Page, userId, role, cancellationToken);
            }
            catch (SqlException ex) when (FullTextSearch.IsUnavailableError(ex))
            {
                fullText.MarkUnavailable(ex);
            }
        }

        var matching = terms.Count > 0 ? MatchLike(visible, terms, pinned) : visible;
        return await PageAsync(matching, query.Sort, number, size, query.After, terms, query.Site?.Page, userId, role, cancellationToken);
    }

    /// <summary>LIB-05: the owners, app or site names and tags of the guides the person can see, for the filters.</summary>
    public async Task<LibraryFilterOptions> FilterOptionsAsync(Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        var visible = await permissions.VisibleGuidesAsync(workspaceId, userId, role, cancellationToken);
        var owners = await (from u in db.Users.AsNoTracking()
                            where visible.Any(g => g.OwnerId == u.Id)
                            orderby u.DisplayName
                            select new { u.Id, u.DisplayName })
            .Take(MaxFilterOptions)
            .ToListAsync(cancellationToken);
        var domains = await visible.Where(g => g.SourceDomain != null)
            .GroupBy(g => g.SourceDomain!)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => g.Key)
            .Take(MaxFilterOptions)
            .ToListAsync(cancellationToken);
        // LIB-05: the desktop apps guides were recorded in.
        var apps = await visible.Where(g => g.SourceApp != null)
            .GroupBy(g => g.SourceApp!)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => g.Key)
            .Take(MaxFilterOptions)
            .ToListAsync(cancellationToken);
        var allTags = await tags.ListForAsync(workspaceId, role, visible, cancellationToken);
        return new LibraryFilterOptions(
            [.. owners.Select(o => (o.Id, o.DisplayName))],
            [.. domains.Order(StringComparer.OrdinalIgnoreCase)],
            allTags,
            [.. apps.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>
    /// COL-04 (ADR 0058): a guide in a folder that requires approvals, of which no version has been approved yet, is
    /// listed only for the people who can edit it: its readers have nothing to read. The folders under one that
    /// requires approvals are few and found first; without any, nothing is held back (NFR-03, ADR 0070). Also answers
    /// who reads which version, for search: null when the person reads every guide as it is.
    /// </summary>
    private async Task<(IQueryable<Guide> Guides, PinnedReading? Pinned)> WithoutUnpublishedAsync(IQueryable<Guide> guides, Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        if (role >= WorkspaceRole.Admin)
        {
            return (guides, null);
        }

        var held = await PinnedReading.FoldersAsync(db, workspaceId, cancellationToken);
        if (held.Count == 0)
        {
            return (guides, null);
        }

        var editable = permissions.EditableGuideIds(workspaceId, userId, role);
        return (guides.Where(g => g.PublishedVersionNumber != null || !held.Contains(g.FolderId) || editable.Contains(g.Id)), new PinnedReading(held, editable));
    }

    /// <summary>The folder, view and LIB-05 filters, in SQL.</summary>
    private async Task<IQueryable<Guide>> FilterAsync(IQueryable<Guide> guides, Guid userId, LibraryQuery query, CancellationToken cancellationToken)
    {
        if (query.FolderId is { } folderId)
        {
            if (query.IsFiltered)
            {
                // Searching or filtering in a folder covers everything below it.
                var path = await db.Folders.AsNoTracking().Where(f => f.Id == folderId).Select(f => f.Path).SingleOrDefaultAsync(cancellationToken) ?? "-";
                guides = guides.Where(g => db.Folders.Any(f => f.Id == g.FolderId && f.Path.StartsWith(path)));
            }
            else
            {
                guides = guides.Where(g => g.FolderId == folderId);
            }
        }

        if (query.FavouritesOnly)
        {
            guides = guides.Where(g => db.Favourites.Any(f => f.UserId == userId && f.ItemType == ItemType.Guide && f.ItemId == g.Id));
        }

        if (query.OwnerId is { } ownerId)
        {
            guides = guides.Where(g => g.OwnerId == ownerId);
        }

        // GUI-01: `site` for the same host widens `domain` to every step, so an extension that sends both finds a guide
        // on a site one of its later steps was recorded on, and a server that knows only `domain` answers as before.
        if (!string.IsNullOrEmpty(query.Domain) && !string.Equals(query.Site?.Host, query.Domain, StringComparison.OrdinalIgnoreCase))
        {
            guides = guides.Where(g => g.SourceDomain == query.Domain);
        }

        // LIB-05: the guides recorded in one desktop app.
        if (!string.IsNullOrEmpty(query.App))
        {
            guides = guides.Where(g => g.SourceApp == query.App);
        }

        if (query.Site is { } site)
        {
            // GUI-01 (ADR 0076): a host name or a page's address; either way, the guides recorded on that host, from
            // their first step or any later one (a guide that signs in on one site and works on another).
            var host = site.Host;
            guides = guides.Where(g => g.SourceDomain == host
                || db.Steps.Any(s => s.GuideId == g.Id && s.PageHost == host && s.Kind == StepKind.Step));
        }

        if (query.TagId is { } tagId)
        {
            guides = guides.Where(g => db.ItemTags.Any(t => t.TagId == tagId && t.ItemType == ItemType.Guide && t.ItemId == g.Id));
        }

        guides = query.Status switch
        {
            StatusFilter.Draft => guides.Where(g => g.Status == GuideStatus.Draft),
            StatusFilter.InReview => guides.Where(g => g.Status == GuideStatus.InReview),
            StatusFilter.Published => guides.Where(g => g.Status == GuideStatus.Published),
            StatusFilter.Archived => guides.Where(g => g.Status == GuideStatus.Archived),
            StatusFilter.All => guides,
            _ => guides.Where(g => g.Status != GuideStatus.Archived),
        };

        if (query.UpdatedFromUtc is { } from)
        {
            guides = guides.Where(g => g.UpdatedUtc >= from);
        }

        if (query.UpdatedBeforeUtc is { } before)
        {
            guides = guides.Where(g => g.UpdatedUtc < before);
        }

        return guides;
    }

    /// <summary>
    /// For each of the <see cref="SearchTerms.MaxTerms"/> terms a search may have: the SQL that makes a temporary table
    /// (on its own, without parameters: a table made inside a parameterised batch would vanish with it), the SQL that
    /// fills it with the guides matching the term, and the SQL that reads it. The names are fixed, never from the request.
    /// </summary>
    private static readonly (string Create, string Fill, string Read)[] TermTables = [.. Enumerable.Range(0, SearchTerms.MaxTerms).Select(i =>
    {
        var table = "#nabu_search_" + i.ToString(CultureInfo.InvariantCulture);
        return (
            $"DROP TABLE IF EXISTS {table}; CREATE TABLE {table} ([Id] uniqueidentifier NOT NULL PRIMARY KEY);",
            $"""
            INSERT INTO {table} ([Id])
            SELECT [KEY] FROM CONTAINSTABLE([Guides], [SearchText], @condition)
            OPTION (RECOMPILE);
            """,
            $"SELECT [Id] AS [Value] FROM {table}");
    })];

    /// <summary>
    /// COL-04 (ADR 0058, amended 2026-12-10): as <see cref="TermTables"/>, the guides whose published version matches
    /// each term, from the full-text index of <c>GuidePublishedSearchTexts</c>.
    /// </summary>
    private static readonly (string Create, string Fill, string Read)[] PublishedTermTables = [.. Enumerable.Range(0, SearchTerms.MaxTerms).Select(i =>
    {
        var table = "#nabu_search_published_" + i.ToString(CultureInfo.InvariantCulture);
        return (
            $"DROP TABLE IF EXISTS {table}; CREATE TABLE {table} ([Id] uniqueidentifier NOT NULL PRIMARY KEY);",
            $"""
            INSERT INTO {table} ([Id])
            SELECT [KEY] FROM CONTAINSTABLE([{SearchTextTriggers.GuidePublishedTable}], [SearchText], @condition)
            OPTION (RECOMPILE);
            """,
            $"SELECT [Id] AS [Value] FROM {table}");
    })];

    /// <summary>
    /// The guides with every term in their title, description or a step's text (NFR-03, ADR 0070). Each term's guides
    /// are taken from the full-text index of <c>Guides.SearchText</c> (every word of a guide, steps in the trash left
    /// out) with <c>CONTAINSTABLE</c>, once, into a temporary table of this request's connection, with a plan made for
    /// that term (a rare word and a word in every guide need different plans); the count and the page then join the
    /// table, whose statistics tell SQL Server how many guides it holds. Asking <c>CONTAINS</c> of each guide and each
    /// step in turn took seconds at 100,000 guides. COL-04: where some guides are read in their published version
    /// (<paramref name="pinned"/>), each term also fills a table from the published words, and each guide is matched
    /// against the words of the version the person reads, in SQL.
    /// </summary>
    private async Task<IQueryable<Guide>> MatchFullTextAsync(IQueryable<Guide> guides, IReadOnlyList<string> terms, PinnedReading? pinned, CancellationToken cancellationToken)
    {
        // Temporary tables last as long as the connection: it stays open until the request's context is disposed.
        await db.Database.OpenConnectionAsync(cancellationToken);
        for (var i = 0; i < terms.Count; i++)
        {
            var condition = SearchTerms.ToPrefixCondition(terms[i]);
            var (create, fill, read) = TermTables[i];
            await db.Database.ExecuteSqlRawAsync(create, cancellationToken);
            await db.Database.ExecuteSqlRawAsync(fill, [new SqlParameter("@condition", condition)], cancellationToken);
            var matching = db.Database.SqlQueryRaw<Guid>(read);
            if (pinned is null)
            {
                guides = guides.Where(g => matching.Contains(g.Id));
                continue;
            }

            var (createPublished, fillPublished, readPublished) = PublishedTermTables[i];
            await db.Database.ExecuteSqlRawAsync(createPublished, cancellationToken);
            await db.Database.ExecuteSqlRawAsync(fillPublished, [new SqlParameter("@condition", condition)], cancellationToken);
            var published = db.Database.SqlQueryRaw<Guid>(readPublished);
            var (held, editable) = (pinned.Folders, pinned.Editable);
            guides = guides.Where(g => (matching.Contains(g.Id) && (!held.Contains(g.FolderId) || editable.Contains(g.Id)))
                || (published.Contains(g.Id) && held.Contains(g.FolderId) && !editable.Contains(g.Id)));
        }

        return guides;
    }

    private IQueryable<Guide> MatchLike(IQueryable<Guide> guides, IReadOnlyList<string> terms, PinnedReading? pinned)
    {
        foreach (var term in terms)
        {
            var pattern = SearchTerms.ToLikePattern(term);
            if (pinned is null)
            {
                guides = guides.Where(g =>
                    EF.Functions.Like(g.Title, pattern, "\\")
                    || EF.Functions.Like(g.DescriptionText, pattern, "\\")
                    || db.Steps.Any(s => s.GuideId == g.Id && EF.Functions.Like(s.InstructionText, pattern, "\\")));
                continue;
            }

            // COL-04: as with Full-Text Search, against the words of the version the person reads.
            var published = db.Database.SqlQuery<Guid>($"SELECT [GuideId] AS [Value] FROM [GuidePublishedSearchTexts] WHERE [SearchText] LIKE {pattern} ESCAPE N'\\'");
            var (held, editable) = (pinned.Folders, pinned.Editable);
            guides = guides.Where(g =>
                ((EF.Functions.Like(g.Title, pattern, "\\")
                        || EF.Functions.Like(g.DescriptionText, pattern, "\\")
                        || db.Steps.Any(s => s.GuideId == g.Id && EF.Functions.Like(s.InstructionText, pattern, "\\")))
                    && (!held.Contains(g.FolderId) || editable.Contains(g.Id)))
                || (published.Contains(g.Id) && held.Contains(g.FolderId) && !editable.Contains(g.Id)));
        }

        return guides;
    }

    private async Task<LibraryPage> PageAsync(
        IQueryable<Guide> guides,
        LibrarySort sort,
        int number,
        int size,
        LibraryCursor? after,
        IReadOnlyList<string> terms,
        string? page,
        Guid userId,
        WorkspaceRole role,
        CancellationToken cancellationToken)
    {
        var total = await guides.CountAsync(cancellationToken);

        // NFR-03 (ADR 0080): keyset paging. A cursor's page is the guides after it in its order, found by the order's
        // index however deep; one guide more says whether there is a page after this one. GUI-01's order has no cursor.
        var keyset = page is null && LibraryCursor.Supports(sort);
        if (after is not null && keyset && after.Sort == sort)
        {
            guides = after.Filter(guides);
        }
        else
        {
            after = null;
        }

        // GUI-01 (ADR 0076): asked about a page, guides with a step on it come first.
        var onPage = OnPage(page);
        var byPage = onPage is null ? null : guides.OrderByDescending(onPage);
        IOrderedQueryable<Guide> Order<TKey>(Expression<Func<Guide, TKey>> key, bool descending = false) => byPage is null
            ? descending ? guides.OrderByDescending(key) : guides.OrderBy(key)
            : descending ? byPage.ThenByDescending(key) : byPage.ThenBy(key);

        // NFR-03 (ADR 0070): the page's guides first, by ID alone, then what is shown of those few. Ordering and skipping
        // whole rows, with their owners and step counts, made a deep page take seconds.
        var ordered = sort switch
        {
            LibrarySort.Oldest => Order(g => g.UpdatedUtc).ThenBy(g => g.Id),
            LibrarySort.Name => Order(g => g.Title).ThenBy(g => g.Id),
            LibrarySort.NameDescending => Order(g => g.Title, descending: true).ThenBy(g => g.Id),
            LibrarySort.Created => Order(g => g.CreatedUtc, descending: true).ThenBy(g => g.Id),
            LibrarySort.CreatedOldest => Order(g => g.CreatedUtc).ThenBy(g => g.Id),
            LibrarySort.MostViewed => Order(g => db.GuideViewTotals.Where(t => t.GuideId == g.Id).Select(t => t.Views).FirstOrDefault(), descending: true)
                .ThenByDescending(g => g.UpdatedUtc).ThenBy(g => g.Id),
            _ => Order(g => g.UpdatedUtc, descending: true).ThenBy(g => g.Id),
        };
        var pageIds = await ordered
            .Skip(after is null ? (number - 1) * size : 0)
            .Take(size + 1)
            .Select(g => g.Id)
            .ToListAsync(cancellationToken);
        var more = pageIds.Count > size;
        if (more)
        {
            pageIds.RemoveAt(size);
        }
        var details = await db.Guides.AsNoTracking()
            .Where(g => pageIds.Contains(g.Id))
            .Select(g => new
            {
                g.Id,
                g.Title,
                g.Status,
                g.SourceDomain,
                g.SourceApp,
                g.OwnerId,
                g.UpdatedUtc,
                g.CreatedUtc,
                g.FolderId,
                OwnerName = db.Users.Where(u => u.Id == g.OwnerId).Select(u => u.DisplayName).FirstOrDefault(),
                StepCount = db.Steps.Count(s => s.GuideId == g.Id && s.Kind == StepKind.Step),
                HasImage = db.Steps.Any(s => s.GuideId == g.Id && s.ImageBlobKey != null),
            })
            .ToDictionaryAsync(r => r.Id, cancellationToken);
        var rows = pageIds.Where(details.ContainsKey).Select(id => details[id]).ToList();

        var ids = rows.Select(r => r.Id).ToList();
        var levels = await permissions.GetGuideLevelsAsync(userId, ids, cancellationToken);
        var guideTags = await tags.ForGuidesAsync(ids, cancellationToken);
        var favourites = await db.Favourites.AsNoTracking()
            .Where(f => f.UserId == userId && f.ItemType == ItemType.Guide && ids.Contains(f.ItemId))
            .Select(f => f.ItemId)
            .ToListAsync(cancellationToken);
        // COL-04: readers of a guide whose folder requires approvals see its published version's title and steps.
        var required = await approvals.RequiredForFoldersAsync([.. rows.Select(r => r.FolderId).Distinct()], cancellationToken);
        var pinned = rows.Where(r => required.GetValueOrDefault(r.FolderId) > 0 && levels[r.Id].Level < AccessLevel.Edit).Select(r => r.Id).ToList();
        var published = pinned.Count == 0
            ? []
            : await (from g in db.Guides.AsNoTracking()
                     join v in db.GuideVersions.AsNoTracking() on g.Id equals v.GuideId
                     where pinned.Contains(g.Id) && v.Number == g.PublishedVersionNumber
                     select new { g.Id, v.Title, v.StepCount, Published = g.PublishedUtc ?? v.CreatedUtc })
                .ToDictionaryAsync(p => p.Id, cancellationToken);
        // GUI-01: which of them have a step on the page asked about. Not said of a guide read in its published version,
        // whose current steps the reader does not see (COL-04).
        var onThisPage = onPage is null
            ? []
            : await db.Guides.AsNoTracking().Where(g => ids.Contains(g.Id) && !pinned.Contains(g.Id)).Where(onPage).Select(g => g.Id).ToListAsync(cancellationToken);
        var items = rows.Select(r =>
            {
                var level = levels[r.Id];
                var isOwner = r.OwnerId == userId;
                var version = published.GetValueOrDefault(r.Id);
                return new LibraryItem(
                    r.Id,
                    version?.Title ?? r.Title,
                    r.Status,
                    r.SourceDomain,
                    r.OwnerId,
                    r.OwnerName ?? string.Empty,
                    version?.StepCount ?? r.StepCount,
                    r.HasImage,
                    version?.Published ?? r.UpdatedUtc,
                    level.Level,
                    IsShared: !isOwner && level.Shared,
                    r.CreatedUtc,
                    r.FolderId,
                    favourites.Contains(r.Id),
                    guideTags.GetValueOrDefault(r.Id) ?? [],
                    ReadsPublishedVersion: pinned.Contains(r.Id),
                    OnPage: onThisPage.Contains(r.Id),
                    SourceApp: r.SourceApp);
            })
            .ToList();
        var next = more && keyset && rows.Count > 0 ? LibraryCursor.After(sort, rows[^1].Id, rows[^1].Title, rows[^1].UpdatedUtc, rows[^1].CreatedUtc) : null;
        return new LibraryPage(items, total, after is null ? number : 0, size, string.Join(' ', terms), next);
    }

    /// <summary>
    /// GUI-01 (ADR 0076): a guide with a step on the page (<see cref="GuideSite.Page"/>): its address, perhaps followed by
    /// a query or a fragment. Null when no page was asked about.
    /// </summary>
    private Expression<Func<Guide, bool>>? OnPage(string? page)
    {
        if (page is null)
        {
            return null;
        }

        var withQuery = page + "?";
        var withFragment = page + "#";
        return g => db.Steps.Any(s => s.GuideId == g.Id && s.Kind == StepKind.Step
            && (s.PageUrl == page || s.PageUrl!.StartsWith(withQuery) || s.PageUrl!.StartsWith(withFragment)));
    }
}
