using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Library;

/// <summary>Whether a library command (trash, folders, tags) did what was asked.</summary>
public enum LibraryOutcome
{
    Done,

    /// <summary>There is no such item or entry for this person: the caller answers 404.</summary>
    NotFound,

    /// <summary>Refused for a reason the person should read (<see cref="TrashResult.Error"/>).</summary>
    Refused,
}

/// <summary>
/// The outcome of a trash command, with the item's <see cref="Name"/> (a guide's title or a folder's name). After a
/// restore, <see cref="FolderId"/> is the folder the item is now in (null for a folder back at the top level) and
/// <see cref="MovedToPersonalSpace"/> says it could not go back where it was. After a deletion, <see cref="EntryId"/>
/// is the new trash entry (for "Undo"). After a restore, <see cref="Item"/> is what came back.
/// </summary>
public sealed record TrashResult(LibraryOutcome Outcome, string? Error = null, string Name = "", Guid? FolderId = null, bool MovedToPersonalSpace = false, Guid? EntryId = null, ItemRef? Item = null)
{
    public static TrashResult NotFound { get; } = new(LibraryOutcome.NotFound);

    public static TrashResult Refused(string error) => new(LibraryOutcome.Refused, error);
}

/// <summary>Where a deleted item was, as far as the person may know.</summary>
/// <param name="FolderId">The folder, or null for a folder that was at the top level.</param>
/// <param name="Name">The folder's name; null for the top level and for personal spaces.</param>
/// <param name="PersonalSpaceOf">For a personal space: whose it is (their display name), or null when it is the person's own.</param>
/// <param name="InTrash">The folder is in the trash itself, so a restore puts the item in the person's personal space.</param>
public sealed record TrashLocation(Guid? FolderId, string? Name, bool IsPersonal, string? PersonalSpaceOf, bool InTrash);

/// <summary>One deletion in the trash (LIB-08).</summary>
/// <param name="Location">Null when the person may not see the folder the item was in.</param>
public sealed record TrashItem(
    Guid EntryId,
    ItemType ItemType,
    Guid ItemId,
    string Name,
    DateTime DeletedUtc,
    DateTime PurgeUtc,
    string? DeletedBy,
    TrashLocation? Location);

/// <summary>A page of the trash, newest deletion first; <see cref="Next"/> continues it.</summary>
public sealed record TrashList(IReadOnlyList<TrashItem> Items, string? Next, int RetentionDays);

/// <summary>
/// LIB-08 (ADR 0031): the trash. Deleting a guide, or a folder with everything in it, makes one trash entry; every item
/// deleted with it carries the entry's ID, so a restore brings back exactly those items and a purge removes exactly
/// them. Whoever may manage an item (as if it were not deleted) sees its entry, restores it and deletes it forever.
/// Entries leave the trash for good when the workspace's retention ends (<see cref="TrashPurgeTask"/>).
/// </summary>
public sealed class TrashService(
    NabuDbContext db,
    IPermissionService permissions,
    FolderService folders,
    IDomainEvents events,
    IBlobStore blobs,
    IOptions<StorageOptions> storage,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<TrashService> logger)
{
    public const int PageSize = 50;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The days an item stays in a workspace's trash: its own setting, or the server's default.</summary>
    public int RetentionDays(int? workspaceSetting) => workspaceSetting ?? storage.Value.DeletedGuideRetentionDays;

    /// <summary>
    /// Moves a guide to the trash. It is then invisible everywhere, its images, links and exports included. Returns the
    /// trash entry, for "Undo" (null when the guide was purged in the meantime).
    /// </summary>
    public async Task<OperationResult<Guid?>> DeleteGuideAsync(GuideAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return OperationResult<Guid?>.Fail(l["Only the guide's owner or a workspace admin can delete it."]);
        }

        var guide = access.Guide;
        for (var attempt = 1; ; attempt++)
        {
            var entry = new TrashEntry { WorkspaceId = guide.WorkspaceId, ItemType = ItemType.Guide, ItemId = guide.Id, DeletedUtc = Now, DeletedByUserId = access.UserId };
            db.TrashEntries.Add(entry);
            guide.DeletedUtc = entry.DeletedUtc;
            guide.TrashEntryId = entry.Id;
            guide.UpdatedUtc = entry.DeletedUtc;
            events.Raise(new GuideDeleted(guide.Id, guide.Title) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Guide {GuideId} moved to the trash by {UserId}.", guide.Id, access.UserId);
                return OperationResult<Guid?>.Ok(entry.Id);
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Someone changed or deleted the guide at the same moment. Nothing was saved: look again.
                db.ChangeTracker.Clear();
                var current = await db.Guides.SingleOrDefaultAsync(g => g.Id == guide.Id, cancellationToken);
                if (current is null || current.DeletedUtc is not null)
                {
                    return OperationResult<Guid?>.Ok(current?.TrashEntryId);
                }

                guide = current;
            }
        }
    }

    /// <summary>PAG-01: moves a page to the trash; the person needs Manage on it. Returns the trash entry, for "Undo".</summary>
    public async Task<OperationResult<Guid?>> DeletePageAsync(Pages.PageAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return OperationResult<Guid?>.Fail(l["Only the page's owner or a workspace admin can delete it."]);
        }

        var page = access.Page;
        var entry = new TrashEntry { WorkspaceId = page.WorkspaceId, ItemType = ItemType.Page, ItemId = page.Id, DeletedUtc = Now, DeletedByUserId = access.UserId };
        db.TrashEntries.Add(entry);
        page.DeletedUtc = entry.DeletedUtc;
        page.TrashEntryId = entry.Id;
        page.UpdatedUtc = entry.DeletedUtc;
        events.Raise(new PageDeleted(page.Id, page.Title) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Changed at the same moment: nothing was saved.
            db.ChangeTracker.Clear();
            return OperationResult<Guid?>.Fail(l["Someone else changed this page in the meantime."]);
        }

        logger.LogInformation("Page {PageId} moved to the trash by {UserId}.", page.Id, access.UserId);
        return OperationResult<Guid?>.Ok(entry.Id);
    }

    /// <summary>
    /// LIB-03: moves a folder to the trash with everything in it (one entry). Items in it that were deleted on their
    /// own before keep their own entries. A personal space cannot be deleted.
    /// </summary>
    public async Task<TrashResult> DeleteFolderAsync(Guid userId, Guid folderId, CancellationToken cancellationToken)
    {
        var folder = await db.Folders.AsNoTracking()
            .Where(f => f.Id == folderId && f.DeletedUtc == null)
            .Select(f => new { f.WorkspaceId, f.Name, f.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        var level = folder is null ? AccessLevel.None : await permissions.GetLevelAsync(userId, ItemRef.Folder(folderId), cancellationToken);
        if (folder is null || level == AccessLevel.None)
        {
            return TrashResult.NotFound;
        }

        if (level < AccessLevel.Manage)
        {
            return TrashResult.Refused(l["You need Manage access to this folder to delete it."]);
        }

        if (folder.Kind == FolderKind.Personal)
        {
            return TrashResult.Refused(l["A personal space cannot be deleted."]);
        }

        var entry = new TrashEntry { WorkspaceId = folder.WorkspaceId, ItemType = ItemType.Folder, ItemId = folderId, DeletedUtc = Now, DeletedByUserId = userId };
        var result = await FolderService.InTreeTransactionAsync(db, folder.WorkspaceId, async ct =>
        {
            var current = await db.Folders.AsNoTracking().Where(f => f.Id == folderId).Select(f => new { f.Path, f.DeletedUtc }).SingleOrDefaultAsync(ct);
            if (current is null || current.DeletedUtc is not null)
            {
                return TrashResult.NotFound;
            }

            if (db.Entry(entry).State == EntityState.Detached)
            {
                db.TrashEntries.Add(entry);
            }

            events.Raise(new FolderDeleted(folderId, folder.Name) { WorkspaceId = folder.WorkspaceId, ActorUserId = userId });
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);

            // Everything below the folder that is not in the trash already goes with it.
            var subtree = db.Folders.Where(f => f.WorkspaceId == folder.WorkspaceId && f.Path.StartsWith(current.Path));
            await subtree.Where(f => f.DeletedUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.DeletedUtc, entry.DeletedUtc).SetProperty(f => f.TrashEntryId, entry.Id), ct);
            await db.Guides.Where(g => g.DeletedUtc == null && subtree.Any(f => f.Id == g.FolderId))
                .ExecuteUpdateAsync(set => set.SetProperty(g => g.DeletedUtc, entry.DeletedUtc).SetProperty(g => g.TrashEntryId, entry.Id), ct);
            await db.Pages.Where(p => p.DeletedUtc == null && subtree.Any(f => f.Id == p.FolderId))
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.DeletedUtc, entry.DeletedUtc).SetProperty(p => p.TrashEntryId, entry.Id), ct);
            return new TrashResult(LibraryOutcome.Done, Name: folder.Name, EntryId: entry.Id);
        }, cancellationToken);

        if (result.Outcome == LibraryOutcome.Done)
        {
            logger.LogInformation("Folder {FolderId} moved to the trash by {UserId}.", folderId, userId);
        }

        return result;
    }

    /// <summary>The trash entries the person may manage, newest first, <see cref="PageSize"/> at a time.</summary>
    public Task<TrashList> ListAsync(Guid workspaceId, Guid userId, WorkspaceRole role, string? after, CancellationToken cancellationToken) =>
        ListAsync(workspaceId, userId, role, after, includePages: true, cancellationToken);

    /// <summary>
    /// The trash entries the person may manage, newest first, <see cref="PageSize"/> at a time; without pages' entries
    /// unless <paramref name="includePages"/> (SEC-08, ADR 0084: a token without <c>pages:read</c>).
    /// </summary>
    public async Task<TrashList> ListAsync(Guid workspaceId, Guid userId, WorkspaceRole role, string? after, bool includePages, CancellationToken cancellationToken)
    {
        var retention = RetentionDays(await db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.TrashRetentionDays).SingleOrDefaultAsync(cancellationToken));
        var query = permissions.ManageableTrash(workspaceId, userId, role);
        if (!includePages)
        {
            query = query.Where(e => e.ItemType != ItemType.Page);
        }

        if (Cursor.TryParse(after, out var cursor))
        {
            query = query.Where(e => e.DeletedUtc < cursor.DeletedUtc || (e.DeletedUtc == cursor.DeletedUtc && e.Id.CompareTo(cursor.Id) < 0));
        }

        var rows = await (from e in query
                          join u in db.Users on e.DeletedByUserId equals u.Id into deleters
                          from u in deleters.DefaultIfEmpty()
                          orderby e.DeletedUtc descending, e.Id descending
                          select new { Entry = e, DeletedBy = u == null ? null : u.DisplayName })
            .Take(PageSize + 1)
            .ToListAsync(cancellationToken);
        var page = rows.Take(PageSize).ToList();

        var guideIds = page.Where(r => r.Entry.ItemType == ItemType.Guide).Select(r => r.Entry.ItemId).ToList();
        var folderIds = page.Where(r => r.Entry.ItemType == ItemType.Folder).Select(r => r.Entry.ItemId).ToList();
        var pageIds = page.Where(r => r.Entry.ItemType == ItemType.Page).Select(r => r.Entry.ItemId).ToList();
        var guides = await db.Guides.AsNoTracking().Where(g => guideIds.Contains(g.Id))
            .Select(g => new { g.Id, Name = g.Title, Location = (Guid?)g.FolderId })
            .ToDictionaryAsync(g => g.Id, cancellationToken);
        var pages = await db.Pages.AsNoTracking().Where(p => pageIds.Contains(p.Id))
            .Select(p => new { p.Id, Name = p.Title, Location = (Guid?)p.FolderId })
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        var deletedFolders = await db.Folders.AsNoTracking().Where(f => folderIds.Contains(f.Id))
            .Select(f => new { f.Id, f.Name, Location = f.ParentId })
            .ToDictionaryAsync(f => f.Id, cancellationToken);

        // Where each item was: shown only when the person may see that folder (as if nothing were in the trash).
        var locationIds = guides.Values.Select(g => g.Location).Concat(pages.Values.Select(p => p.Location)).Concat(deletedFolders.Values.Select(f => f.Location)).OfType<Guid>().Distinct().ToList();
        var locations = await (from f in db.Folders.AsNoTracking()
                               where locationIds.Contains(f.Id)
                               join o in db.Users on f.OwnerUserId equals o.Id into owners
                               from o in owners.DefaultIfEmpty()
                               select new { f.Id, f.Name, f.Kind, f.OwnerUserId, Owner = o == null ? null : o.DisplayName, InTrash = f.DeletedUtc != null })
            .ToDictionaryAsync(f => f.Id, cancellationToken);
        var visible = await permissions.GetLevelsIgnoringTrashAsync(userId, [.. locationIds.Select(ItemRef.Folder)], cancellationToken);

        TrashLocation? LocationOf(Guid? folderId)
        {
            if (folderId is not { } id)
            {
                return new TrashLocation(null, null, IsPersonal: false, PersonalSpaceOf: null, InTrash: false);
            }

            if (!locations.TryGetValue(id, out var f) || visible.GetValueOrDefault(ItemRef.Folder(id)) < AccessLevel.View)
            {
                return null;
            }

            var personal = f.Kind == FolderKind.Personal;
            return new TrashLocation(id, personal ? null : f.Name, personal, personal && f.OwnerUserId != userId ? f.Owner : null, f.InTrash);
        }

        var items = new List<TrashItem>(page.Count);
        foreach (var row in page)
        {
            var e = row.Entry;
            var (name, location) = e.ItemType switch
            {
                ItemType.Guide => guides.TryGetValue(e.ItemId, out var g) ? (g.Name, LocationOf(g.Location)) : (string.Empty, null),
                ItemType.Page => pages.TryGetValue(e.ItemId, out var p) ? (p.Name, LocationOf(p.Location)) : (string.Empty, null),
                _ => deletedFolders.TryGetValue(e.ItemId, out var f) ? (f.Name, LocationOf(f.Location)) : (string.Empty, null),
            };
            items.Add(new TrashItem(e.Id, e.ItemType, e.ItemId, name, e.DeletedUtc, e.DeletedUtc.AddDays(retention), row.DeletedBy, location));
        }

        var next = rows.Count > PageSize ? new Cursor(page[^1].Entry.DeletedUtc, page[^1].Entry.Id).ToString() : null;
        return new TrashList(items, next, retention);
    }

    /// <summary>
    /// Restores everything deleted with an entry. It goes back where it was; if that folder is gone or in the trash
    /// itself, it goes into the personal space of the person restoring it, where nobody gains access to it.
    /// </summary>
    public Task<TrashResult> RestoreAsync(Guid userId, Guid entryId, CancellationToken cancellationToken) =>
        RestoreAsync(userId, entryId, workspaceId: null, cancellationToken);

    /// <summary>
    /// As <see cref="RestoreAsync(Guid, Guid, CancellationToken)"/>, for an entry of <paramref name="workspaceId"/>
    /// only when given: the API acts in one workspace, and an entry of another answers 404 (ADR 0084).
    /// </summary>
    public async Task<TrashResult> RestoreAsync(Guid userId, Guid entryId, Guid? workspaceId, CancellationToken cancellationToken)
    {
        if (await FindManageableAsync(userId, entryId, workspaceId, cancellationToken) is not { } entry)
        {
            return TrashResult.NotFound;
        }

        var result = await FolderService.InTreeTransactionAsync(db, entry.WorkspaceId, async ct =>
        {
            if (!await db.TrashEntries.AnyAsync(e => e.Id == entryId, ct))
            {
                return TrashResult.NotFound;
            }

            Guid? folderId;
            var moved = false;
            string name;
            if (entry.ItemType == ItemType.Guide)
            {
                var guide = await db.Guides.AsNoTracking().Where(g => g.Id == entry.ItemId).Select(g => new { g.Title, g.FolderId }).SingleAsync(ct);
                name = guide.Title;
                folderId = guide.FolderId;
                if (!await db.Folders.AnyAsync(f => f.Id == guide.FolderId && f.DeletedUtc == null, ct))
                {
                    folderId = await folders.EnsurePersonalFolderAsync(entry.WorkspaceId, userId, ct);
                    await db.Guides.Where(g => g.Id == entry.ItemId).ExecuteUpdateAsync(set => set.SetProperty(g => g.FolderId, folderId.Value), ct);
                    moved = true;
                }

                events.Raise(new GuideRestored(entry.ItemId, name) { WorkspaceId = entry.WorkspaceId, ActorUserId = userId });
            }
            else if (entry.ItemType == ItemType.Page)
            {
                var restoredPage = await db.Pages.AsNoTracking().Where(p => p.Id == entry.ItemId).Select(p => new { p.Title, p.FolderId }).SingleAsync(ct);
                name = restoredPage.Title;
                folderId = restoredPage.FolderId;
                if (!await db.Folders.AnyAsync(f => f.Id == restoredPage.FolderId && f.DeletedUtc == null, ct))
                {
                    folderId = await folders.EnsurePersonalFolderAsync(entry.WorkspaceId, userId, ct);
                    await db.Pages.Where(p => p.Id == entry.ItemId).ExecuteUpdateAsync(set => set.SetProperty(p => p.FolderId, folderId.Value), ct);
                    moved = true;
                }

                events.Raise(new PageRestored(entry.ItemId, name) { WorkspaceId = entry.WorkspaceId, ActorUserId = userId });
            }
            else
            {
                var folder = await db.Folders.AsNoTracking().Where(f => f.Id == entry.ItemId).Select(f => new { f.Name, f.Path, f.ParentId }).SingleAsync(ct);
                name = folder.Name;
                folderId = folder.ParentId;
                if (folder.ParentId is { } parentId && !await db.Folders.AnyAsync(f => f.Id == parentId && f.DeletedUtc == null, ct))
                {
                    // A personal space is at the top level, so the subtree ends up no deeper than it was.
                    var personalId = await folders.EnsurePersonalFolderAsync(entry.WorkspaceId, userId, ct);
                    var personal = await db.Folders.AsNoTracking().Where(f => f.Id == personalId).Select(f => new FolderPlace(f.Id, f.Path, f.BoundaryPath)).SingleAsync(ct);
                    await FolderService.MoveSubtreeAsync(db, entry.WorkspaceId, entry.ItemId, folder.Path, personal, ct);
                    folderId = personalId;
                    moved = true;
                }

                await db.Folders.Where(f => f.TrashEntryId == entryId)
                    .ExecuteUpdateAsync(set => set.SetProperty(f => f.DeletedUtc, (DateTime?)null).SetProperty(f => f.TrashEntryId, (Guid?)null), ct);
                events.Raise(new FolderRestored(entry.ItemId, name) { WorkspaceId = entry.WorkspaceId, ActorUserId = userId });
            }

            await db.Guides.Where(g => g.TrashEntryId == entryId)
                .ExecuteUpdateAsync(set => set.SetProperty(g => g.DeletedUtc, (DateTime?)null).SetProperty(g => g.TrashEntryId, (Guid?)null), ct);
            await db.Pages.Where(p => p.TrashEntryId == entryId)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.DeletedUtc, (DateTime?)null).SetProperty(p => p.TrashEntryId, (Guid?)null), ct);
            await db.TrashEntries.Where(e => e.Id == entryId).ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return new TrashResult(LibraryOutcome.Done, Name: name, FolderId: folderId, MovedToPersonalSpace: moved, Item: new ItemRef(entry.ItemType, entry.ItemId));
        }, cancellationToken);

        if (result.Outcome == LibraryOutcome.Done)
        {
            permissions.Forget();
            logger.LogInformation("Trash entry {EntryId} ({ItemType} {ItemId}) restored by {UserId}.", entryId, entry.ItemType, entry.ItemId, userId);
        }

        return result;
    }

    /// <summary>"Delete forever": purges an entry now instead of when its retention ends.</summary>
    public Task<TrashResult> DeleteForeverAsync(Guid userId, Guid entryId, CancellationToken cancellationToken) =>
        DeleteForeverAsync(userId, entryId, workspaceId: null, cancellationToken);

    /// <summary>
    /// As <see cref="DeleteForeverAsync(Guid, Guid, CancellationToken)"/>, for an entry of <paramref name="workspaceId"/>
    /// only when given (ADR 0084).
    /// </summary>
    public async Task<TrashResult> DeleteForeverAsync(Guid userId, Guid entryId, Guid? workspaceId, CancellationToken cancellationToken)
    {
        if (await FindManageableAsync(userId, entryId, workspaceId, cancellationToken) is not { } entry)
        {
            return TrashResult.NotFound;
        }

        var name = entry.ItemType switch
        {
            ItemType.Guide => await db.Guides.Where(g => g.Id == entry.ItemId).Select(g => g.Title).SingleOrDefaultAsync(cancellationToken),
            ItemType.Page => await db.Pages.Where(p => p.Id == entry.ItemId).Select(p => p.Title).SingleOrDefaultAsync(cancellationToken),
            _ => await db.Folders.Where(f => f.Id == entry.ItemId).Select(f => f.Name).SingleOrDefaultAsync(cancellationToken),
        };
        return await PurgeAsync(entryId, userId, PurgeReasons.Manual, cancellationToken) switch
        {
            PurgeOutcome.Purged => new TrashResult(LibraryOutcome.Done, Name: name ?? string.Empty),
            PurgeOutcome.Blocked => TrashResult.Refused(l["Some items in this folder were deleted on their own earlier and are still in the trash. The folder can be deleted forever once they have left the trash."]),
            _ => TrashResult.NotFound,
        };
    }

    /// <summary>
    /// Removes an entry for good: its guides with their steps, links and exports, its folders, and their tags,
    /// favourites and grants. Recordings only lose their link to the guide; images are swept once nothing shows them
    /// (ADR 0027). A folder is not purged while something in it belongs to another, older entry: that entry is purged
    /// first (it is older, so its retention ends first).
    /// </summary>
    internal async Task<PurgeOutcome> PurgeAsync(Guid entryId, Guid? actorUserId, string reason, CancellationToken cancellationToken)
    {
        var entry = await db.TrashEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == entryId, cancellationToken);
        if (entry is null)
        {
            return PurgeOutcome.Gone;
        }

        List<string> exports = [];
        var guides = 0;
        var outcome = await FolderService.InTreeTransactionAsync(db, entry.WorkspaceId, async ct =>
        {
            exports = [];
            if (!await db.TrashEntries.AnyAsync(e => e.Id == entryId, ct))
            {
                return PurgeOutcome.Gone;
            }

            IQueryable<Core.Guides.Guide> guideRows;
            IQueryable<Core.Pages.Page> pageRows;
            IQueryable<Folder>? folderRows = null;
            string name;
            if (entry.ItemType == ItemType.Guide)
            {
                guideRows = db.Guides.Where(g => g.Id == entry.ItemId && g.TrashEntryId == entryId);
                pageRows = db.Pages.Where(p => false);
                name = await guideRows.Select(g => g.Title).SingleOrDefaultAsync(ct) ?? string.Empty;
            }
            else if (entry.ItemType == ItemType.Page)
            {
                guideRows = db.Guides.Where(g => false);
                pageRows = db.Pages.Where(p => p.Id == entry.ItemId && p.TrashEntryId == entryId);
                name = await pageRows.Select(p => p.Title).SingleOrDefaultAsync(ct) ?? string.Empty;
            }
            else
            {
                var root = await db.Folders.AsNoTracking().Where(f => f.Id == entry.ItemId).Select(f => new { f.Path, f.Name }).SingleOrDefaultAsync(ct);
                name = root?.Name ?? string.Empty;
                var rootPath = root?.Path ?? "-";
                var subtree = db.Folders.Where(f => f.WorkspaceId == entry.WorkspaceId && f.Path.StartsWith(rootPath));
                if (await subtree.AnyAsync(f => f.TrashEntryId != null && f.TrashEntryId != entryId, ct)
                    || await db.Guides.AnyAsync(g => g.TrashEntryId != null && g.TrashEntryId != entryId && subtree.Any(f => f.Id == g.FolderId), ct)
                    || await db.Pages.AnyAsync(p => p.TrashEntryId != null && p.TrashEntryId != entryId && subtree.Any(f => f.Id == p.FolderId), ct))
                {
                    return PurgeOutcome.Blocked;
                }

                // Everything below the folder goes, including anything added in the moment it was deleted.
                folderRows = subtree;
                guideRows = db.Guides.Where(g => subtree.Any(f => f.Id == g.FolderId));
                pageRows = db.Pages.Where(p => subtree.Any(f => f.Id == p.FolderId));
            }

            guides = await guideRows.CountAsync(ct);
            exports = await db.ExportFiles.Where(e => e.BlobKey != null && (guideRows.Any(g => g.Id == e.GuideId) || pageRows.Any(p => p.Id == e.PageId))).Select(e => e.BlobKey!).ToListAsync(ct);
            await db.Recordings.Where(r => guideRows.Any(g => g.Id == r.GuideId)).ExecuteUpdateAsync(set => set.SetProperty(r => r.GuideId, (Guid?)null), ct);
            await db.ItemTags.Where(t => t.ItemType == ItemType.Guide && guideRows.Any(g => g.Id == t.ItemId)).ExecuteDeleteAsync(ct);
            await db.Favourites.Where(f => f.ItemType == ItemType.Guide && guideRows.Any(g => g.Id == f.ItemId)).ExecuteDeleteAsync(ct);
            await db.Grants.Where(gr => gr.ItemType == ItemType.Guide && guideRows.Any(g => g.Id == gr.ItemId)).ExecuteDeleteAsync(ct);

            // COL-01 (ADR 0040): comments go with their guide (their mentions with them), and COL-06 (ADR 0041) the
            // notifications about it.
            await db.Comments.Where(c => c.ItemType == ItemType.Guide && guideRows.Any(g => g.Id == c.ItemId)).ExecuteDeleteAsync(ct);
            await db.Notifications.Where(n => n.ItemType == ItemType.Guide && guideRows.Any(g => g.Id == n.ItemId)).ExecuteDeleteAsync(ct);
            await guideRows.ExecuteDeleteAsync(ct);

            // PAG-01: pages go with their blocks (their files are swept once nothing shows them, ADR 0027); ADR 0074:
            // with their comments, share links and exports, as guides; their versions and reviews go with them (keys to Pages).
            await db.Comments.Where(c => c.ItemType == ItemType.Page && pageRows.Any(p => p.Id == c.ItemId)).ExecuteDeleteAsync(ct);
            await db.ShareLinks.Where(l => pageRows.Any(p => p.Id == l.PageId)).ExecuteDeleteAsync(ct);
            await db.ExportFiles.Where(e => pageRows.Any(p => p.Id == e.PageId)).ExecuteDeleteAsync(ct);
            await db.ItemTags.Where(t => t.ItemType == ItemType.Page && pageRows.Any(p => p.Id == t.ItemId)).ExecuteDeleteAsync(ct);
            await db.Favourites.Where(f => f.ItemType == ItemType.Page && pageRows.Any(p => p.Id == f.ItemId)).ExecuteDeleteAsync(ct);
            await db.Grants.Where(gr => gr.ItemType == ItemType.Page && pageRows.Any(p => p.Id == gr.ItemId)).ExecuteDeleteAsync(ct);
            await db.Notifications.Where(n => n.ItemType == ItemType.Page && pageRows.Any(p => p.Id == n.ItemId)).ExecuteDeleteAsync(ct);
            await db.PageBlocks.Where(b => pageRows.Any(p => p.Id == b.PageId)).ExecuteDeleteAsync(ct);
            await pageRows.ExecuteDeleteAsync(ct);
            if (folderRows is not null)
            {
                await db.ItemTags.Where(t => t.ItemType == ItemType.Folder && folderRows.Any(f => f.Id == t.ItemId)).ExecuteDeleteAsync(ct);
                await db.Favourites.Where(f => f.ItemType == ItemType.Folder && folderRows.Any(x => x.Id == f.ItemId)).ExecuteDeleteAsync(ct);
                await db.Grants.Where(gr => gr.ItemType == ItemType.Folder && folderRows.Any(f => f.Id == gr.ItemId)).ExecuteDeleteAsync(ct);
                await db.Notifications.Where(n => n.ItemType == ItemType.Folder && folderRows.Any(f => f.Id == n.ItemId)).ExecuteDeleteAsync(ct);
                await folderRows.ExecuteDeleteAsync(ct);
            }

            await db.TrashEntries.Where(e => e.Id == entryId).ExecuteDeleteAsync(ct);
            events.Raise(entry.ItemType switch
            {
                ItemType.Guide => new GuidePurged(entry.ItemId, name, reason) { WorkspaceId = entry.WorkspaceId, ActorUserId = actorUserId },
                ItemType.Page => new PagePurged(entry.ItemId, name, reason) { WorkspaceId = entry.WorkspaceId, ActorUserId = actorUserId },
                _ => (DomainEvent)new FolderPurged(entry.ItemId, name, reason) { WorkspaceId = entry.WorkspaceId, ActorUserId = actorUserId },
            });
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return PurgeOutcome.Purged;
        }, cancellationToken);

        if (outcome == PurgeOutcome.Purged)
        {
            // Export files belong to their guide alone. A file left behind by a failure here is swept later.
            foreach (var key in exports)
            {
                await blobs.DeleteAsync(key, cancellationToken);
            }

            logger.LogInformation(
                "Trash entry {EntryId} ({ItemType} {ItemId}) removed for good ({Reason}) with {Guides} guides and {Files} export files.",
                entryId, entry.ItemType, entry.ItemId, reason, guides, exports.Count);
        }

        return outcome;
    }

    /// <summary>
    /// The kind of item an entry of <paramref name="workspaceId"/> holds, if the person may manage it; null otherwise, as
    /// for an entry that does not exist. The API checks the token's page scopes with it (ADR 0084).
    /// </summary>
    public async Task<ItemType?> EntryTypeAsync(Guid userId, Guid entryId, Guid workspaceId, CancellationToken cancellationToken) =>
        (await FindManageableAsync(userId, entryId, workspaceId, cancellationToken))?.ItemType;

    /// <summary>True when <paramref name="text"/> is a position in the trash list, as <see cref="TrashList.Next"/> gives.</summary>
    public static bool IsCursor(string? text) => Cursor.TryParse(text, out _);

    /// <summary>
    /// The entry, if the person may manage its item (as if it were not deleted) and it is in <paramref name="workspaceId"/>
    /// (when given); null answers 404.
    /// </summary>
    private async Task<TrashEntry?> FindManageableAsync(Guid userId, Guid entryId, Guid? workspaceId, CancellationToken cancellationToken)
    {
        var entry = await db.TrashEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == entryId, cancellationToken);
        if (entry is null || (workspaceId is { } workspace && entry.WorkspaceId != workspace))
        {
            return null;
        }

        var item = new ItemRef(entry.ItemType, entry.ItemId);
        var levels = await permissions.GetLevelsIgnoringTrashAsync(userId, [item], cancellationToken);
        return levels.GetValueOrDefault(item) >= AccessLevel.Manage ? entry : null;
    }

    /// <summary>A position in the trash list: after this deletion.</summary>
    private readonly record struct Cursor(DateTime DeletedUtc, Guid Id)
    {
        public override string ToString() => $"{DeletedUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{Id:N}";

        public static bool TryParse(string? text, out Cursor cursor)
        {
            cursor = default;
            var parts = (text ?? string.Empty).Split('-');
            if (parts.Length != 2
                || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                || !Guid.TryParseExact(parts[1], "N", out var id))
            {
                return false;
            }

            cursor = new Cursor(new DateTime(ticks, DateTimeKind.Utc), id);
            return true;
        }
    }
}

/// <summary>What happened to a trash entry asked to be purged.</summary>
internal enum PurgeOutcome
{
    Purged,

    /// <summary>It was restored or purged already.</summary>
    Gone,

    /// <summary>A folder holding items of another, older entry; it is purged after that one.</summary>
    Blocked,
}
