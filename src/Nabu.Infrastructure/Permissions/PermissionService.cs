using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Permissions;

/// <summary>A person's level on a guide, and whether it comes from a grant on the guide itself ("shared with you").</summary>
public readonly record struct GuideLevel(AccessLevel Level, bool Shared);

/// <summary>
/// WP-1 and ADR 0025: the one place that answers "can this person do this with this item?" for guides, folders and
/// pages. Every page, API endpoint, search, media URL, export and hub asks here, so the answer for an item someone
/// cannot see is the same everywhere: it does not exist. Answers are cached for the request (the service is scoped).
/// </summary>
public interface IPermissionService
{
    /// <summary>The person's level on an item (<see cref="AccessLevel.None"/> when it does not exist for them).</summary>
    Task<AccessLevel> GetLevelAsync(Guid userId, ItemRef item, CancellationToken cancellationToken);

    /// <summary>Levels on many guides at once, for lists.</summary>
    Task<IReadOnlyDictionary<Guid, GuideLevel>> GetGuideLevelsAsync(Guid userId, IReadOnlyCollection<Guid> guideIds, CancellationToken cancellationToken);

    /// <summary>Loads a guide (tracked, so the caller can change it) with the person's level, or null when they cannot see it.</summary>
    Task<GuideAccess?> FindGuideAsync(Guid guideId, Guid userId, CancellationToken cancellationToken);

    /// <summary>PAG-01: loads a page (tracked) with the person's level, or null when they cannot see it.</summary>
    Task<Pages.PageAccess?> FindPageAsync(Guid pageId, Guid userId, CancellationToken cancellationToken);

    /// <summary>PAG-01: the pages of a workspace the person can see, as a query filtered in SQL; must agree with <see cref="GetLevelAsync"/>.</summary>
    IQueryable<Core.Pages.Page> VisiblePages(Guid workspaceId, Guid userId, WorkspaceRole role);

    /// <summary>The guides of a workspace the person can see, as a query filtered in SQL (NFR-03); must agree with <see cref="GetLevelAsync"/>.</summary>
    IQueryable<Guide> VisibleGuides(Guid workspaceId, Guid userId, WorkspaceRole role);

    /// <summary>
    /// NFR-03 (ADR 0070): the same guides as <see cref="VisibleGuides"/>, for lists over a whole library. The folders the
    /// person reads in, the guides granted to them and the folders in the trash are few and looked up first, so SQL
    /// Server filters the guides on short lists of IDs rather than on the rule for each guide.
    /// </summary>
    Task<IQueryable<Guide>> VisibleGuidesAsync(Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken);

    /// <summary>
    /// COL-04: the IDs of the guides of a workspace the person can edit (Edit or Manage), as a query filtered in SQL;
    /// must agree with <see cref="GetLevelAsync"/>.
    /// </summary>
    IQueryable<Guid> EditableGuideIds(Guid workspaceId, Guid userId, WorkspaceRole role);

    /// <summary>
    /// COL-04 (ADR 0074): the IDs of the pages of a workspace the person can edit (Edit or Manage), as a query filtered
    /// in SQL, as <see cref="EditableGuideIds"/> for guides; must agree with <see cref="GetLevelAsync"/>.
    /// </summary>
    IQueryable<Guid> EditablePageIds(Guid workspaceId, Guid userId, WorkspaceRole role);

    /// <summary>LIB-03: whether the person may add guides or folders to a folder.</summary>
    Task<bool> CanCreateInAsync(Guid userId, Guid folderId, CancellationToken cancellationToken);

    /// <summary>LIB-03: levels on many folders at once, for the folder tree.</summary>
    Task<IReadOnlyDictionary<Guid, AccessLevel>> GetFolderLevelsAsync(Guid userId, IReadOnlyCollection<Guid> folderIds, CancellationToken cancellationToken);

    /// <summary>LIB-03: the folders of a workspace the person can see, as a query filtered in SQL; must agree with <see cref="GetLevelAsync"/>.</summary>
    IQueryable<Folder> VisibleFolders(Guid workspaceId, Guid userId, WorkspaceRole role);

    /// <summary>
    /// LIB-08 (ADR 0031): the levels the person would have on these items if they and their folders were not in the
    /// trash. Manage on a deleted item lets someone see it in the trash, restore it and delete it forever. Items that
    /// no longer exist are <see cref="AccessLevel.None"/>.
    /// </summary>
    Task<IReadOnlyDictionary<ItemRef, AccessLevel>> GetLevelsIgnoringTrashAsync(Guid userId, IReadOnlyCollection<ItemRef> items, CancellationToken cancellationToken);

    /// <summary>
    /// LIB-08 (ADR 0031): the trash entries of a workspace the person may see, restore and delete forever (Manage on
    /// the deleted item, as <see cref="GetLevelsIgnoringTrashAsync"/> answers), as a query filtered in SQL.
    /// </summary>
    IQueryable<TrashEntry> ManageableTrash(Guid workspaceId, Guid userId, WorkspaceRole role);

    /// <summary>Forgets cached answers after the request changed grants, memberships or folders.</summary>
    void Forget();
}

internal sealed class PermissionService(NabuDbContext db) : IPermissionService
{
    private readonly Dictionary<(Guid User, ItemRef Item), GuideLevel> _levels = [];
    private readonly Dictionary<(Guid User, Guid Workspace), WorkspaceRole?> _roles = [];
    private readonly Dictionary<Guid, IReadOnlyList<Guid>> _teams = [];

    public async Task<AccessLevel> GetLevelAsync(Guid userId, ItemRef item, CancellationToken cancellationToken)
    {
        if (_levels.TryGetValue((userId, item), out var cached))
        {
            return cached.Level;
        }

        return item.Type switch
        {
            ItemType.Guide => (await GetGuideLevelsAsync(userId, [item.Id], cancellationToken)).GetValueOrDefault(item.Id).Level,
            ItemType.Folder => await GetFolderLevelAsync(userId, item.Id, cancellationToken),
            ItemType.Page => await GetPageLevelAsync(userId, item.Id, cancellationToken),
            _ => AccessLevel.None,
        };
    }

    /// <summary>PAG-01 (ADR 0059): a page's level is worked out as a guide's: its owner, its folders' grants, its own.</summary>
    private async Task<AccessLevel> GetPageLevelAsync(Guid userId, Guid pageId, CancellationToken cancellationToken)
    {
        var page = await (from p in db.Pages.AsNoTracking()
                          join f in db.Folders.AsNoTracking() on p.FolderId equals f.Id
                          where p.Id == pageId
                          select new { p.Id, p.WorkspaceId, p.OwnerId, Deleted = p.DeletedUtc != null, f.Path }).SingleOrDefaultAsync(cancellationToken);
        var item = ItemRef.Page(pageId);
        if (page is null)
        {
            _levels[(userId, item)] = default;
            return AccessLevel.None;
        }

        var facts = await LoadFactsAsync(userId, [new Subject(item, page.WorkspaceId, page.OwnerId == userId, page.Path, page.Deleted)], cancellationToken);
        _levels[(userId, item)] = facts.GetValueOrDefault(item);
        return _levels[(userId, item)].Level;
    }

    public async Task<Pages.PageAccess?> FindPageAsync(Guid pageId, Guid userId, CancellationToken cancellationToken)
    {
        var level = await GetLevelAsync(userId, ItemRef.Page(pageId), cancellationToken);
        if (level == AccessLevel.None)
        {
            return null;
        }

        var page = await db.Pages.SingleOrDefaultAsync(p => p.Id == pageId && p.DeletedUtc == null, cancellationToken);
        if (page is null || await RoleAsync(page.WorkspaceId, userId, cancellationToken) is not { } role)
        {
            return null;
        }

        return new Pages.PageAccess(page, userId, role, level);
    }

    public IQueryable<Core.Pages.Page> VisiblePages(Guid workspaceId, Guid userId, WorkspaceRole role)
    {
        var pages = db.Pages.AsNoTracking().Where(p => p.WorkspaceId == workspaceId && p.DeletedUtc == null);
        if (role >= WorkspaceRole.Admin)
        {
            return pages.Where(p => db.Folders.Any(f => f.Id == p.FolderId && f.DeletedUtc == null));
        }

        // As VisibleGuides.
        var teams = db.TeamMembers.Where(m => m.UserId == userId).Select(m => m.TeamId);
        var mine = db.Grants.Where(gr => gr.WorkspaceId == workspaceId
            && ((gr.PrincipalType == PrincipalType.User && gr.PrincipalId == userId) || (gr.PrincipalType == PrincipalType.Team && teams.Contains(gr.PrincipalId))));
        var roleDefault = role is WorkspaceRole.Editor or WorkspaceRole.Viewer;
        return from p in pages
               join f in db.Folders on p.FolderId equals f.Id
               where f.DeletedUtc == null
                   && (p.OwnerId == userId
                       || (roleDefault && f.BoundaryPath == null)
                       || mine.Any(gr => gr.ItemType == ItemType.Page && gr.ItemId == p.Id)
                       || mine.Any(gr => gr.ItemType == ItemType.Folder && db.Folders.Any(gf => gf.Id == gr.ItemId
                           && f.Path.StartsWith(gf.Path)
                           && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath)))))
               select p;
    }

    public async Task<IReadOnlyDictionary<Guid, GuideLevel>> GetGuideLevelsAsync(Guid userId, IReadOnlyCollection<Guid> guideIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guideIds);
        var result = new Dictionary<Guid, GuideLevel>();
        var missing = guideIds.Where(id => !_levels.ContainsKey((userId, ItemRef.Guide(id)))).Distinct().ToList();
        if (missing.Count > 0)
        {
            var guides = await (from g in db.Guides.AsNoTracking()
                                join f in db.Folders.AsNoTracking() on g.FolderId equals f.Id
                                where missing.Contains(g.Id)
                                select new { g.Id, g.WorkspaceId, g.OwnerId, Deleted = g.DeletedUtc != null, f.Path }).ToListAsync(cancellationToken);
            var facts = await LoadFactsAsync(
                userId,
                [.. guides.Select(g => new Subject(ItemRef.Guide(g.Id), g.WorkspaceId, g.OwnerId == userId, g.Path, g.Deleted))],
                cancellationToken);
            foreach (var id in missing)
            {
                _levels[(userId, ItemRef.Guide(id))] = facts.GetValueOrDefault(ItemRef.Guide(id));
            }
        }

        foreach (var id in guideIds)
        {
            result[id] = _levels[(userId, ItemRef.Guide(id))];
        }

        return result;
    }

    public async Task<GuideAccess?> FindGuideAsync(Guid guideId, Guid userId, CancellationToken cancellationToken)
    {
        var level = await GetLevelAsync(userId, ItemRef.Guide(guideId), cancellationToken);
        if (level == AccessLevel.None)
        {
            return null;
        }

        var guide = await db.Guides.SingleOrDefaultAsync(g => g.Id == guideId && g.DeletedUtc == null, cancellationToken);
        if (guide is null || await RoleAsync(guide.WorkspaceId, userId, cancellationToken) is not { } role)
        {
            return null;
        }

        return new GuideAccess(guide, userId, role, level);
    }

    public IQueryable<Guide> VisibleGuides(Guid workspaceId, Guid userId, WorkspaceRole role)
    {
        var guides = db.Guides.AsNoTracking().Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null);
        if (role >= WorkspaceRole.Admin)
        {
            return guides.Where(g => db.Folders.Any(f => f.Id == g.FolderId && f.DeletedUtc == null));
        }

        // NFR-03 (ADR 0070): which folders a person reads in depends on folders and grants alone, so it is worked out
        // once for each folder, not once for each guide: with 100,000 guides that is the difference between seconds and
        // milliseconds. The rule is the one it always was.
        var readableFolders = ReadableFolderIds(workspaceId, userId, role);
        var liveFolders = db.Folders.Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc == null).Select(f => f.Id);
        var grantedGuides = GrantedGuideIds(workspaceId, userId);
        return guides.Where(g => readableFolders.Contains(g.FolderId)
            || ((g.OwnerId == userId || grantedGuides.Contains(g.Id)) && liveFolders.Contains(g.FolderId)));
    }

    /// <summary>How many IDs a list sent to SQL Server may hold (one parameter each); above it the rule stays in SQL.</summary>
    public const int MaxListedIds = 1000;

    public async Task<IQueryable<Guide>> VisibleGuidesAsync(Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        var guides = db.Guides.AsNoTracking().Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null);
        var trashed = await db.Folders.AsNoTracking()
            .Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc != null)
            .Select(f => f.Id)
            .Take(MaxListedIds + 1)
            .ToListAsync(cancellationToken);
        if (trashed.Count > MaxListedIds)
        {
            return VisibleGuides(workspaceId, userId, role);
        }

        if (role >= WorkspaceRole.Admin)
        {
            return trashed.Count == 0 ? guides : guides.Where(g => !trashed.Contains(g.FolderId));
        }

        var folders = await ReadableFolderIds(workspaceId, userId, role).Take(MaxListedIds + 1).ToListAsync(cancellationToken);
        var granted = await GrantedGuideIds(workspaceId, userId).Take(MaxListedIds + 1).ToListAsync(cancellationToken);
        if (folders.Count > MaxListedIds || granted.Count > MaxListedIds)
        {
            return VisibleGuides(workspaceId, userId, role);
        }

        return guides.Where(g => folders.Contains(g.FolderId)
            || ((g.OwnerId == userId || granted.Contains(g.Id)) && !trashed.Contains(g.FolderId)));
    }

    /// <summary>Grants to the person, or to a team of theirs.</summary>
    private IQueryable<Grant> GrantsOf(Guid workspaceId, Guid userId)
    {
        var teams = db.TeamMembers.Where(m => m.UserId == userId).Select(m => m.TeamId);
        return db.Grants.Where(gr => gr.WorkspaceId == workspaceId
            && ((gr.PrincipalType == PrincipalType.User && gr.PrincipalId == userId) || (gr.PrincipalType == PrincipalType.Team && teams.Contains(gr.PrincipalId))));
    }

    /// <summary>
    /// The folders, not in the trash, whose every guide the person reads: outside Restricted folders for Editors and
    /// Viewers (the role default), and wherever a folder grant reaches, down to the next Restricted folder.
    /// </summary>
    private IQueryable<Guid> ReadableFolderIds(Guid workspaceId, Guid userId, WorkspaceRole role)
    {
        var mine = GrantsOf(workspaceId, userId);
        var roleDefault = role is WorkspaceRole.Editor or WorkspaceRole.Viewer;
        return db.Folders
            .Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc == null
                && ((roleDefault && f.BoundaryPath == null)
                    || mine.Any(gr => gr.ItemType == ItemType.Folder && db.Folders.Any(gf => gf.Id == gr.ItemId
                        && f.Path.StartsWith(gf.Path)
                        && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath))))))
            .Select(f => f.Id);
    }

    /// <summary>The guides granted to the person, or a team of theirs, one by one.</summary>
    private IQueryable<Guid> GrantedGuideIds(Guid workspaceId, Guid userId) =>
        GrantsOf(workspaceId, userId).Where(gr => gr.ItemType == ItemType.Guide).Select(gr => gr.ItemId);

    public IQueryable<Guid> EditableGuideIds(Guid workspaceId, Guid userId, WorkspaceRole role)
    {
        var guides = db.Guides.AsNoTracking().Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null);
        if (role >= WorkspaceRole.Admin)
        {
            return guides.Select(g => g.Id);
        }

        if (PermissionRules.Cap(role) < AccessLevel.Edit)
        {
            // Viewers and Guests never edit, whatever they own or are given.
            return guides.Where(g => false).Select(g => g.Id);
        }

        // As VisibleGuides, with only the grants that give Edit or Manage, and no role default (it gives View); the
        // folders are worked out once each (NFR-03).
        var teams = db.TeamMembers.Where(m => m.UserId == userId).Select(m => m.TeamId);
        var mine = db.Grants.Where(gr => gr.WorkspaceId == workspaceId && gr.Level >= AccessLevel.Edit
            && ((gr.PrincipalType == PrincipalType.User && gr.PrincipalId == userId) || (gr.PrincipalType == PrincipalType.Team && teams.Contains(gr.PrincipalId))));
        var editableFolders = db.Folders
            .Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc == null
                && mine.Any(gr => gr.ItemType == ItemType.Folder && db.Folders.Any(gf => gf.Id == gr.ItemId
                    && f.Path.StartsWith(gf.Path)
                    && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath)))))
            .Select(f => f.Id);
        var liveFolders = db.Folders.Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc == null).Select(f => f.Id);
        var grantedGuides = mine.Where(gr => gr.ItemType == ItemType.Guide).Select(gr => gr.ItemId);
        return guides
            .Where(g => editableFolders.Contains(g.FolderId)
                || ((g.OwnerId == userId || grantedGuides.Contains(g.Id)) && liveFolders.Contains(g.FolderId)))
            .Select(g => g.Id);
    }

    public IQueryable<Guid> EditablePageIds(Guid workspaceId, Guid userId, WorkspaceRole role)
    {
        var pages = db.Pages.AsNoTracking().Where(p => p.WorkspaceId == workspaceId && p.DeletedUtc == null);
        if (role >= WorkspaceRole.Admin)
        {
            return pages.Select(p => p.Id);
        }

        if (PermissionRules.Cap(role) < AccessLevel.Edit)
        {
            return pages.Where(p => false).Select(p => p.Id);
        }

        // As EditableGuideIds: a page's level is worked out as a guide's (ADR 0059).
        var teams = db.TeamMembers.Where(m => m.UserId == userId).Select(m => m.TeamId);
        var mine = db.Grants.Where(gr => gr.WorkspaceId == workspaceId && gr.Level >= AccessLevel.Edit
            && ((gr.PrincipalType == PrincipalType.User && gr.PrincipalId == userId) || (gr.PrincipalType == PrincipalType.Team && teams.Contains(gr.PrincipalId))));
        var editableFolders = db.Folders
            .Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc == null
                && mine.Any(gr => gr.ItemType == ItemType.Folder && db.Folders.Any(gf => gf.Id == gr.ItemId
                    && f.Path.StartsWith(gf.Path)
                    && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath)))))
            .Select(f => f.Id);
        var liveFolders = db.Folders.Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc == null).Select(f => f.Id);
        var grantedPages = mine.Where(gr => gr.ItemType == ItemType.Page).Select(gr => gr.ItemId);
        return pages
            .Where(p => editableFolders.Contains(p.FolderId)
                || ((p.OwnerId == userId || grantedPages.Contains(p.Id)) && liveFolders.Contains(p.FolderId)))
            .Select(p => p.Id);
    }

    public async Task<bool> CanCreateInAsync(Guid userId, Guid folderId, CancellationToken cancellationToken)
    {
        var folder = await db.Folders.AsNoTracking().Where(f => f.Id == folderId).Select(f => new { f.WorkspaceId, f.Path, Deleted = f.DeletedUtc != null }).SingleOrDefaultAsync(cancellationToken);
        if (folder is null)
        {
            return false;
        }

        var facts = await BuildFactsAsync(userId, new Subject(ItemRef.Folder(folderId), folder.WorkspaceId, IsOwner: false, folder.Path, folder.Deleted), cancellationToken);
        return PermissionRules.CanCreateIn(facts);
    }

    public async Task<IReadOnlyDictionary<Guid, AccessLevel>> GetFolderLevelsAsync(Guid userId, IReadOnlyCollection<Guid> folderIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folderIds);
        var ids = folderIds.Distinct().ToList();
        var subjects = ids.Count == 0
            ? []
            : await db.Folders.AsNoTracking()
                .Where(f => ids.Contains(f.Id))
                .Select(f => new Subject(new ItemRef(ItemType.Folder, f.Id), f.WorkspaceId, f.OwnerUserId == userId, f.Path, f.DeletedUtc != null))
                .ToListAsync(cancellationToken);
        var facts = await LoadFactsInternalAsync(userId, subjects, cancellationToken);
        var result = new Dictionary<Guid, AccessLevel>();
        foreach (var id in ids)
        {
            var level = facts.TryGetValue(ItemRef.Folder(id), out var f) ? PermissionRules.Resolve(f) : AccessLevel.None;
            _levels[(userId, ItemRef.Folder(id))] = new GuideLevel(level, false);
            result[id] = level;
        }

        return result;
    }

    public IQueryable<Folder> VisibleFolders(Guid workspaceId, Guid userId, WorkspaceRole role)
    {
        var folders = db.Folders.AsNoTracking().Where(f => f.WorkspaceId == workspaceId && f.DeletedUtc == null);
        if (role >= WorkspaceRole.Admin)
        {
            return folders;
        }

        // As VisibleGuides: one's own personal space, the role default outside Restricted folders, and grants on the
        // folder or a folder above it, down to the nearest Restricted folder.
        var teams = db.TeamMembers.Where(m => m.UserId == userId).Select(m => m.TeamId);
        var mine = db.Grants.Where(gr => gr.WorkspaceId == workspaceId && gr.ItemType == ItemType.Folder
            && ((gr.PrincipalType == PrincipalType.User && gr.PrincipalId == userId) || (gr.PrincipalType == PrincipalType.Team && teams.Contains(gr.PrincipalId))));
        var roleDefault = role is WorkspaceRole.Editor or WorkspaceRole.Viewer;
        return folders.Where(f => f.OwnerUserId == userId
            || (roleDefault && f.BoundaryPath == null)
            || mine.Any(gr => db.Folders.Any(gf => gf.Id == gr.ItemId
                && f.Path.StartsWith(gf.Path)
                && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath)))));
    }

    public async Task<IReadOnlyDictionary<ItemRef, AccessLevel>> GetLevelsIgnoringTrashAsync(Guid userId, IReadOnlyCollection<ItemRef> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        var guideIds = items.Where(i => i.Type == ItemType.Guide).Select(i => i.Id).Distinct().ToList();
        var folderIds = items.Where(i => i.Type == ItemType.Folder).Select(i => i.Id).Distinct().ToList();
        var pageIds = items.Where(i => i.Type == ItemType.Page).Select(i => i.Id).Distinct().ToList();
        var subjects = new List<Subject>();
        if (pageIds.Count > 0)
        {
            subjects.AddRange(await (from p in db.Pages.AsNoTracking()
                                     join f in db.Folders.AsNoTracking() on p.FolderId equals f.Id
                                     where pageIds.Contains(p.Id)
                                     select new Subject(new ItemRef(ItemType.Page, p.Id), p.WorkspaceId, p.OwnerId == userId, f.Path, false)).ToListAsync(cancellationToken));
        }

        if (guideIds.Count > 0)
        {
            subjects.AddRange(await (from g in db.Guides.AsNoTracking()
                                     join f in db.Folders.AsNoTracking() on g.FolderId equals f.Id
                                     where guideIds.Contains(g.Id)
                                     select new Subject(new ItemRef(ItemType.Guide, g.Id), g.WorkspaceId, g.OwnerId == userId, f.Path, false)).ToListAsync(cancellationToken));
        }

        if (folderIds.Count > 0)
        {
            subjects.AddRange(await db.Folders.AsNoTracking()
                .Where(f => folderIds.Contains(f.Id))
                .Select(f => new Subject(new ItemRef(ItemType.Folder, f.Id), f.WorkspaceId, f.OwnerUserId == userId, f.Path, false))
                .ToListAsync(cancellationToken));
        }

        var facts = await LoadFactsInternalAsync(userId, subjects, cancellationToken, ignoreTrash: true);
        return items.Distinct().ToDictionary(i => i, i => facts.TryGetValue(i, out var f) ? PermissionRules.Resolve(f) : AccessLevel.None);
    }

    public IQueryable<TrashEntry> ManageableTrash(Guid workspaceId, Guid userId, WorkspaceRole role)
    {
        var entries = db.TrashEntries.AsNoTracking().Where(e => e.WorkspaceId == workspaceId);
        if (role >= WorkspaceRole.Admin)
        {
            return entries;
        }

        if (PermissionRules.Cap(role) < AccessLevel.Manage)
        {
            return entries.Where(e => false);
        }

        // Manage comes from owning the item or from a Manage grant (to the person or a team of theirs) on it or on a
        // folder above it, down to the nearest Restricted folder: the rule of PermissionRules.Resolve, in SQL. Role
        // defaults never reach Manage, so they play no part.
        var teams = db.TeamMembers.Where(m => m.UserId == userId).Select(m => m.TeamId);
        var mine = db.Grants.Where(gr => gr.WorkspaceId == workspaceId && gr.Level >= AccessLevel.Manage
            && ((gr.PrincipalType == PrincipalType.User && gr.PrincipalId == userId) || (gr.PrincipalType == PrincipalType.Team && teams.Contains(gr.PrincipalId))));
        var folderGrants = mine.Where(gr => gr.ItemType == ItemType.Folder);
        return entries.Where(e =>
            (e.ItemType == ItemType.Guide && db.Guides.Any(g => g.Id == e.ItemId
                && (g.OwnerId == userId
                    || mine.Any(gr => gr.ItemType == ItemType.Guide && gr.ItemId == g.Id)
                    || db.Folders.Any(f => f.Id == g.FolderId && folderGrants.Any(gr => db.Folders.Any(gf => gf.Id == gr.ItemId
                        && f.Path.StartsWith(gf.Path)
                        && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath))))))))
            || (e.ItemType == ItemType.Page && db.Pages.Any(p => p.Id == e.ItemId
                && (p.OwnerId == userId
                    || mine.Any(gr => gr.ItemType == ItemType.Page && gr.ItemId == p.Id)
                    || db.Folders.Any(f => f.Id == p.FolderId && folderGrants.Any(gr => db.Folders.Any(gf => gf.Id == gr.ItemId
                        && f.Path.StartsWith(gf.Path)
                        && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath))))))))
            || (e.ItemType == ItemType.Folder && db.Folders.Any(f => f.Id == e.ItemId
                && (f.OwnerUserId == userId
                    || folderGrants.Any(gr => db.Folders.Any(gf => gf.Id == gr.ItemId
                        && f.Path.StartsWith(gf.Path)
                        && (f.BoundaryPath == null || gf.Path.StartsWith(f.BoundaryPath))))))));
    }

    public void Forget()
    {
        _levels.Clear();
        _roles.Clear();
        _teams.Clear();
    }

    private async Task<AccessLevel> GetFolderLevelAsync(Guid userId, Guid folderId, CancellationToken cancellationToken)
    {
        var folder = await db.Folders.AsNoTracking()
            .Where(f => f.Id == folderId)
            .Select(f => new { f.WorkspaceId, f.Path, f.OwnerUserId, Deleted = f.DeletedUtc != null })
            .SingleOrDefaultAsync(cancellationToken);
        var level = folder is null
            ? AccessLevel.None
            : PermissionRules.Resolve(await BuildFactsAsync(userId, new Subject(ItemRef.Folder(folderId), folder.WorkspaceId, folder.OwnerUserId == userId, folder.Path, folder.Deleted), cancellationToken));
        _levels[(userId, ItemRef.Folder(folderId))] = new GuideLevel(level, false);
        return level;
    }

    private async Task<PermissionFacts> BuildFactsAsync(Guid userId, Subject subject, CancellationToken cancellationToken)
    {
        var all = await LoadFactsInternalAsync(userId, [subject], cancellationToken);
        return all[subject.Item];
    }

    /// <summary>Resolves every subject's level with a fixed number of queries, whatever the number of subjects.</summary>
    private async Task<Dictionary<ItemRef, GuideLevel>> LoadFactsAsync(Guid userId, IReadOnlyList<Subject> subjects, CancellationToken cancellationToken)
    {
        var facts = await LoadFactsInternalAsync(userId, subjects, cancellationToken);
        return facts.ToDictionary(f => f.Key, f => new GuideLevel(PermissionRules.Resolve(f.Value), f.Value.Grants.ContainsKey(f.Key.Id)));
    }

    private async Task<Dictionary<ItemRef, PermissionFacts>> LoadFactsInternalAsync(Guid userId, IReadOnlyList<Subject> subjects, CancellationToken cancellationToken, bool ignoreTrash = false)
    {
        var result = new Dictionary<ItemRef, PermissionFacts>();
        if (subjects.Count == 0)
        {
            return result;
        }

        foreach (var workspaceId in subjects.Select(s => s.WorkspaceId).Distinct())
        {
            await RoleAsync(workspaceId, userId, cancellationToken);
        }

        var folderIds = subjects.SelectMany(s => Folder.IdsIn(s.Path)).Distinct().ToList();
        var folders = await db.Folders.AsNoTracking()
            .Where(f => folderIds.Contains(f.Id))
            .Select(f => new { f.Id, f.IsRestricted, Deleted = f.DeletedUtc != null })
            .ToDictionaryAsync(f => f.Id, cancellationToken);
        var teams = await TeamsAsync(userId, cancellationToken);
        var itemIds = subjects.Where(s => s.Item.Type != ItemType.Folder).Select(s => s.Item.Id).Distinct().ToList();
        var grants = await db.Grants.AsNoTracking()
            .Where(gr => ((gr.PrincipalType == PrincipalType.User && gr.PrincipalId == userId) || (gr.PrincipalType == PrincipalType.Team && teams.Contains(gr.PrincipalId)))
                && ((gr.ItemType == ItemType.Folder && folderIds.Contains(gr.ItemId)) || (gr.ItemType != ItemType.Folder && itemIds.Contains(gr.ItemId))))
            .GroupBy(gr => new { gr.ItemType, gr.ItemId })
            .Select(g => new { g.Key.ItemType, g.Key.ItemId, Level = g.Max(x => x.Level) })
            .ToListAsync(cancellationToken);
        var folderGrants = grants.Where(g => g.ItemType == ItemType.Folder).ToDictionary(g => g.ItemId, g => g.Level);

        foreach (var subject in subjects)
        {
            var chain = Folder.IdsIn(subject.Path).Select(id => folders.TryGetValue(id, out var f) ? f : null).ToList();
            var nodes = chain.Where(f => f is not null).Select(f => new FolderNode(f!.Id, f.IsRestricted)).ToList();
            var subjectGrants = new Dictionary<Guid, AccessLevel>();
            foreach (var node in nodes)
            {
                if (folderGrants.TryGetValue(node.Id, out var level))
                {
                    subjectGrants[node.Id] = level;
                }
            }

            if (subject.Item.Type != ItemType.Folder && grants.FirstOrDefault(g => g.ItemType == subject.Item.Type && g.ItemId == subject.Item.Id) is { } own)
            {
                subjectGrants[subject.Item.Id] = own.Level;
            }

            // An item whose folder (or a folder above it) is missing or in the trash is not there for anyone. Asked as
            // if nothing were in the trash (LIB-08), only a missing folder counts.
            var deleted = ignoreTrash ? chain.Any(f => f is null) : subject.Deleted || chain.Any(f => f is null || f.Deleted);
            result[subject.Item] = new PermissionFacts(_roles[(userId, subject.WorkspaceId)], subject.IsOwner, nodes, subjectGrants, subject.Item.Id, deleted);
        }

        return result;
    }

    private async Task<WorkspaceRole?> RoleAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        if (!_roles.TryGetValue((userId, workspaceId), out var role))
        {
            role = await db.WorkspaceMembers.AsNoTracking()
                .Where(m => m.WorkspaceId == workspaceId && m.UserId == userId)
                .Select(m => (WorkspaceRole?)m.Role)
                .SingleOrDefaultAsync(cancellationToken);
            _roles[(userId, workspaceId)] = role;
        }

        return role;
    }

    private async Task<IReadOnlyList<Guid>> TeamsAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!_teams.TryGetValue(userId, out var teams))
        {
            teams = await db.TeamMembers.AsNoTracking().Where(m => m.UserId == userId).Select(m => m.TeamId).ToListAsync(cancellationToken);
            _teams[userId] = teams;
        }

        return teams;
    }

    private sealed record Subject(ItemRef Item, Guid WorkspaceId, bool IsOwner, string Path, bool Deleted);
}
