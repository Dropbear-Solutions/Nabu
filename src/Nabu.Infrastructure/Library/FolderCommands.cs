using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Library;

/// <summary>A folder in the tree as the person sees it, with what they may do with it.</summary>
/// <param name="ParentId">Its parent; null at the top level, and when the person cannot see the parent.</param>
/// <param name="OwnerName">For a personal space, whose it is.</param>
/// <param name="CanCreateIn">Whether the person may add guides and folders to it.</param>
public sealed record FolderView(
    Guid Id,
    Guid? ParentId,
    string Name,
    FolderKind Kind,
    bool IsRestricted,
    Guid? OwnerUserId,
    string? OwnerName,
    AccessLevel Level,
    bool CanCreateIn,
    int RequiredApprovals = 0)
{
    public bool CanEdit => Level >= AccessLevel.Edit;

    public bool CanManage => Level >= AccessLevel.Manage;
}

/// <summary>The outcome of a folder command; <see cref="FolderId"/> is the folder made, changed or moved into.</summary>
public sealed record FolderResult(LibraryOutcome Outcome, string? Error = null, Guid? FolderId = null)
{
    public static FolderResult NotFound { get; } = new(LibraryOutcome.NotFound);

    public static FolderResult Refused(string error) => new(LibraryOutcome.Refused, error);

    public static FolderResult Done(Guid? folderId) => new(LibraryOutcome.Done, FolderId: folderId);
}

/// <summary>
/// LIB-03 (ADR 0026): the folder tree and its commands: create, rename, move and Restricted, and moving guides between
/// folders. Deleting a folder goes to the trash (<see cref="TrashService"/>). Every command checks the person's level
/// through <see cref="IPermissionService"/>; a folder they cannot see does not exist for them. Changes to the shape of
/// the tree hold the workspace's tree lock.
/// </summary>
public sealed class FolderCommands(
    NabuDbContext db,
    IPermissionService permissions,
    IDomainEvents events,
    Guides.ApprovalPolicy policy,
    Nabu.Core.Jobs.IJobQueue jobs,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<FolderCommands> logger)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The folders the person can see. A folder whose parent they cannot see is shown at the top level, so nothing
    /// about the hidden parent shows. Their own personal space comes first, others' personal spaces (admins) last.
    /// </summary>
    public async Task<IReadOnlyList<FolderView>> TreeAsync(Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        if (role == WorkspaceRole.Guest)
        {
            // USR-07 (ADR 0025): Guests never see the folder tree, only what is shared with them.
            return [];
        }

        var rows = await (from f in permissions.VisibleFolders(workspaceId, userId, role)
                          join o in db.Users on f.OwnerUserId equals o.Id into owners
                          from o in owners.DefaultIfEmpty()
                          select new { f.Id, f.ParentId, f.Name, f.Kind, f.IsRestricted, f.OwnerUserId, f.BoundaryPath, f.RequiredApprovals, OwnerName = o == null ? null : o.DisplayName })
            .ToListAsync(cancellationToken);
        var visible = rows.Select(r => r.Id).ToHashSet();
        var levels = await permissions.GetFolderLevelsAsync(userId, visible, cancellationToken);
        var canRecord = WorkspacePermissions.CanRecord(role);
        return [.. rows
            .Select(r =>
            {
                var level = levels.GetValueOrDefault(r.Id);
                var parent = r.ParentId is { } p && visible.Contains(p) ? p : (Guid?)null;
                return new FolderView(r.Id, parent, r.Name, r.Kind, r.IsRestricted, r.OwnerUserId, r.OwnerName, level, canRecord && (r.BoundaryPath is null || level >= AccessLevel.Edit), r.RequiredApprovals);
            })
            .OrderBy(f => f.Kind != FolderKind.Personal ? 1 : f.OwnerUserId == userId ? 0 : 2)
            .ThenBy(f => f.Kind == FolderKind.Personal ? f.OwnerName : f.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// Makes a folder at the top level or in <paramref name="parentId"/> (Editors and above, where they may add things).
    /// The person who makes it gets Manage on it.
    /// </summary>
    public async Task<FolderResult> CreateAsync(Guid workspaceId, Guid userId, WorkspaceRole role, Guid? parentId, string? name, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanRecord(role))
        {
            return FolderResult.Refused(l["Viewers cannot create folders."]);
        }

        if (Folder.CleanName(name) is not { } clean)
        {
            return FolderResult.Refused(l["Enter a folder name of up to {0} characters.", Folder.NameMaxLength]);
        }

        if (parentId is { } visibleParent)
        {
            if (await permissions.GetLevelAsync(userId, ItemRef.Folder(visibleParent), cancellationToken) == AccessLevel.None)
            {
                return FolderResult.NotFound;
            }

            if (!await permissions.CanCreateInAsync(userId, visibleParent, cancellationToken))
            {
                return FolderResult.Refused(l["You cannot add folders to this folder."]);
            }
        }

        var folder = new Folder { WorkspaceId = workspaceId, ParentId = parentId, Name = clean, Kind = FolderKind.Shared, CreatedUtc = Now, CreatedByUserId = userId };
        var result = await FolderService.InTreeTransactionAsync(db, workspaceId, async ct =>
        {
            FolderPlace? parent = null;
            if (parentId is { } id)
            {
                parent = await db.Folders.AsNoTracking()
                    .Where(f => f.Id == id && f.WorkspaceId == workspaceId && f.DeletedUtc == null)
                    .Select(f => new FolderPlace(f.Id, f.Path, f.BoundaryPath))
                    .SingleOrDefaultAsync(ct);
                if (parent is null)
                {
                    return FolderResult.NotFound;
                }

                if (Folder.DepthOf(parent.Path) >= Folder.MaxDepth)
                {
                    return FolderResult.Refused(l["Folders can be nested at most {0} deep.", Folder.MaxDepth]);
                }
            }

            folder.Path = Folder.PathFor(parent?.Path, folder.Id);
            folder.BoundaryPath = parent?.BoundaryPath;
            if (db.Entry(folder).State == EntityState.Detached)
            {
                db.Folders.Add(folder);

                // Whoever makes a folder manages it (renames, moves, deletes and shares it), as the owner of a guide does.
                db.Grants.Add(new Grant
                {
                    WorkspaceId = workspaceId,
                    ItemType = ItemType.Folder,
                    ItemId = folder.Id,
                    PrincipalType = PrincipalType.User,
                    PrincipalId = userId,
                    Level = AccessLevel.Manage,
                    CreatedByUserId = userId,
                    CreatedUtc = folder.CreatedUtc,
                });
            }

            events.Raise(new FolderCreated(folder.Id, clean, parentId) { WorkspaceId = workspaceId, ActorUserId = userId });
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return FolderResult.Done(folder.Id);
        }, cancellationToken);
        permissions.Forget();
        return result;
    }

    /// <summary>Renames a folder (Edit needed). Personal spaces keep their name.</summary>
    public async Task<FolderResult> RenameAsync(Guid userId, Guid folderId, string? name, CancellationToken cancellationToken)
    {
        var folder = await db.Folders.SingleOrDefaultAsync(f => f.Id == folderId && f.DeletedUtc == null, cancellationToken);
        var level = folder is null ? AccessLevel.None : await permissions.GetLevelAsync(userId, ItemRef.Folder(folderId), cancellationToken);
        if (folder is null || level == AccessLevel.None)
        {
            return FolderResult.NotFound;
        }

        if (level < AccessLevel.Edit)
        {
            return FolderResult.Refused(l["You need Edit access to this folder to rename it."]);
        }

        if (folder.Kind == FolderKind.Personal)
        {
            return FolderResult.Refused(l["A personal space cannot be renamed."]);
        }

        if (Folder.CleanName(name) is not { } clean)
        {
            return FolderResult.Refused(l["Enter a folder name of up to {0} characters.", Folder.NameMaxLength]);
        }

        if (string.Equals(clean, folder.Name, StringComparison.Ordinal))
        {
            return FolderResult.Done(folderId);
        }

        var previous = folder.Name;
        folder.Name = clean;
        events.Raise(new FolderRenamed(folderId, clean, previous) { WorkspaceId = folder.WorkspaceId, ActorUserId = userId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return FolderResult.Refused(l["Someone else changed this folder at the same time. Try again."]);
        }

        return FolderResult.Done(folderId);
    }

    /// <summary>
    /// Moves a folder with everything in it to the top level (<paramref name="newParentId"/> null) or into another
    /// folder. Manage is needed on the folder, and the right to add folders to the new place. What the folders above
    /// pass down changes with the place; grants on the folder and below it go with it.
    /// </summary>
    public async Task<FolderResult> MoveAsync(Guid userId, Guid folderId, Guid? newParentId, CancellationToken cancellationToken)
    {
        var folder = await db.Folders.AsNoTracking()
            .Where(f => f.Id == folderId && f.DeletedUtc == null)
            .Select(f => new { f.WorkspaceId, f.ParentId, f.Name, f.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        var level = folder is null ? AccessLevel.None : await permissions.GetLevelAsync(userId, ItemRef.Folder(folderId), cancellationToken);
        if (folder is null || level == AccessLevel.None)
        {
            return FolderResult.NotFound;
        }

        if (level < AccessLevel.Manage)
        {
            return FolderResult.Refused(l["You need Manage access to this folder to move it."]);
        }

        if (folder.Kind == FolderKind.Personal)
        {
            return FolderResult.Refused(l["A personal space cannot be moved."]);
        }

        if (newParentId == folder.ParentId)
        {
            return FolderResult.Done(newParentId);
        }

        if (newParentId is { } target)
        {
            if (await permissions.GetLevelAsync(userId, ItemRef.Folder(target), cancellationToken) == AccessLevel.None)
            {
                return FolderResult.NotFound;
            }

            if (!await permissions.CanCreateInAsync(userId, target, cancellationToken))
            {
                return FolderResult.Refused(l["You cannot move folders into that folder."]);
            }
        }

        var result = await FolderService.InTreeTransactionAsync(db, folder.WorkspaceId, async ct =>
        {
            var current = await db.Folders.AsNoTracking().Where(f => f.Id == folderId && f.DeletedUtc == null).Select(f => f.Path).SingleOrDefaultAsync(ct);
            FolderPlace? parent = null;
            if (newParentId is { } id)
            {
                parent = await db.Folders.AsNoTracking()
                    .Where(f => f.Id == id && f.WorkspaceId == folder.WorkspaceId && f.DeletedUtc == null)
                    .Select(f => new FolderPlace(f.Id, f.Path, f.BoundaryPath))
                    .SingleOrDefaultAsync(ct);
                if (parent is null)
                {
                    return FolderResult.NotFound;
                }
            }

            if (current is null)
            {
                return FolderResult.NotFound;
            }

            if (parent is not null && parent.Path.StartsWith(current, StringComparison.Ordinal))
            {
                return FolderResult.Refused(l["A folder cannot be moved into itself or into a folder inside it."]);
            }

            // The deepest folder of the subtree must stay within the limit at the new place.
            var deepest = await db.Folders.Where(f => f.WorkspaceId == folder.WorkspaceId && f.Path.StartsWith(current))
                .OrderByDescending(f => f.Path.Length).Select(f => f.Path).FirstAsync(ct);
            var newDepth = parent is null ? 1 : Folder.DepthOf(parent.Path) + 1;
            if (newDepth + Folder.DepthOf(deepest) - Folder.DepthOf(current) > Folder.MaxDepth)
            {
                return FolderResult.Refused(l["Folders can be nested at most {0} deep.", Folder.MaxDepth]);
            }

            await FolderService.MoveSubtreeAsync(db, folder.WorkspaceId, folderId, current, parent, ct);
            events.Raise(new FolderMoved(folderId, folder.Name, folder.ParentId, newParentId) { WorkspaceId = folder.WorkspaceId, ActorUserId = userId });
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return FolderResult.Done(newParentId);
        }, cancellationToken);
        permissions.Forget();
        if (result.Outcome == LibraryOutcome.Done)
        {
            logger.LogInformation("Folder {FolderId} moved by {UserId} to {ParentId}.", folderId, userId, newParentId);
        }

        return result;
    }

    /// <summary>
    /// USR-06: makes a folder Restricted (inside it only grants on it or below count; no role defaults) or open again.
    /// Manage is needed. A personal space is always Restricted.
    /// </summary>
    public async Task<FolderResult> SetRestrictedAsync(Guid userId, Guid folderId, bool restricted, CancellationToken cancellationToken)
    {
        var folder = await db.Folders.AsNoTracking()
            .Where(f => f.Id == folderId && f.DeletedUtc == null)
            .Select(f => new { f.WorkspaceId, f.Name, f.Kind, f.ParentId })
            .SingleOrDefaultAsync(cancellationToken);
        var level = folder is null ? AccessLevel.None : await permissions.GetLevelAsync(userId, ItemRef.Folder(folderId), cancellationToken);
        if (folder is null || level == AccessLevel.None)
        {
            return FolderResult.NotFound;
        }

        if (level < AccessLevel.Manage)
        {
            return FolderResult.Refused(l["You need Manage access to this folder to change who can see it."]);
        }

        if (folder.Kind == FolderKind.Personal)
        {
            return FolderResult.Refused(l["A personal space is always restricted."]);
        }

        var result = await FolderService.InTreeTransactionAsync(db, folder.WorkspaceId, async ct =>
        {
            var current = await db.Folders.AsNoTracking().Where(f => f.Id == folderId && f.DeletedUtc == null).Select(f => new { f.Path, f.IsRestricted }).SingleOrDefaultAsync(ct);
            if (current is null)
            {
                return FolderResult.NotFound;
            }

            if (current.IsRestricted == restricted)
            {
                return FolderResult.Done(folderId);
            }

            var subtree = db.Folders.Where(f => f.WorkspaceId == folder.WorkspaceId && f.Path.StartsWith(current.Path));
            if (restricted)
            {
                // Everything below whose boundary was above this folder now stops here.
                await subtree.Where(f => f.BoundaryPath == null || !f.BoundaryPath.StartsWith(current.Path))
                    .ExecuteUpdateAsync(set => set.SetProperty(f => f.BoundaryPath, current.Path), ct);
            }
            else
            {
                var above = folder.ParentId is { } parentId
                    ? await db.Folders.AsNoTracking().Where(f => f.Id == parentId).Select(f => f.BoundaryPath).SingleAsync(ct)
                    : null;
                await subtree.Where(f => f.BoundaryPath == current.Path)
                    .ExecuteUpdateAsync(set => set.SetProperty(f => f.BoundaryPath, above), ct);
            }

            await db.Folders.Where(f => f.Id == folderId).ExecuteUpdateAsync(set => set.SetProperty(f => f.IsRestricted, restricted), ct);
            events.Raise(new FolderRestrictionChanged(folderId, folder.Name, restricted ? "true" : "false") { WorkspaceId = folder.WorkspaceId, ActorUserId = userId });
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return FolderResult.Done(folderId);
        }, cancellationToken);
        permissions.Forget();
        return result;
    }

    /// <summary>
    /// COL-04 (ADR 0058): how many approvals a change to a guide in this folder, or in a folder below it, needs before
    /// its readers get it (0 for none; a folder below cannot ask for fewer). Manage is needed; a personal space is one
    /// person's own and requires none. When the folder starts to require approvals, guides below it that readers could
    /// see keep what they saw as their published version (<see cref="Guides.PublishExistingGuidesJob"/>).
    /// </summary>
    public async Task<FolderResult> SetRequiredApprovalsAsync(Guid userId, Guid folderId, int required, CancellationToken cancellationToken)
    {
        var folder = await db.Folders.AsNoTracking()
            .Where(f => f.Id == folderId && f.DeletedUtc == null)
            .Select(f => new { f.WorkspaceId, f.Name, f.Kind, f.Path, f.RequiredApprovals })
            .SingleOrDefaultAsync(cancellationToken);
        var level = folder is null ? AccessLevel.None : await permissions.GetLevelAsync(userId, ItemRef.Folder(folderId), cancellationToken);
        if (folder is null || level == AccessLevel.None)
        {
            return FolderResult.NotFound;
        }

        if (level < AccessLevel.Manage)
        {
            return FolderResult.Refused(l["You need Manage access to this folder to change what it requires."]);
        }

        if (folder.Kind == FolderKind.Personal)
        {
            return FolderResult.Refused(l["A personal space cannot require approvals."]);
        }

        if (required < 0 || required > Guides.ApprovalPolicy.MaxRequired)
        {
            return FolderResult.Refused(l["Choose from 0 to {0} approvals.", Guides.ApprovalPolicy.MaxRequired]);
        }

        if (required == folder.RequiredApprovals)
        {
            return FolderResult.Done(folderId);
        }

        var before = await policy.RequiredForPathAsync(folder.Path, cancellationToken);
        await db.InTransactionAsync(
            async ct =>
            {
                await db.Folders.Where(f => f.Id == folderId).ExecuteUpdateAsync(set => set.SetProperty(f => f.RequiredApprovals, required), ct);
                events.Raise(new FolderApprovalsChanged(folderId, folder.Name, folder.RequiredApprovals, required) { WorkspaceId = folder.WorkspaceId, ActorUserId = userId });
                if (before == 0 && required > 0)
                {
                    jobs.Enqueue(new Guides.PublishExistingGuidesJob(folderId), workspaceId: folder.WorkspaceId);
                }

                return true;
            },
            cancellationToken);
        logger.LogInformation("Folder {FolderId} now requires {Required} approvals (was {Previous}), set by {UserId}.", folderId, required, folder.RequiredApprovals, userId);
        return FolderResult.Done(folderId);
    }

    /// <summary>
    /// Moves a guide into another folder: Manage is needed on the guide and the right to add guides to the folder. Who
    /// can see the guide then follows its new folder; grants on the guide itself go with it.
    /// </summary>
    public Task<FolderResult> MoveGuideAsync(GuideAccess access, Guid folderId, CancellationToken cancellationToken) =>
        MoveItemAsync(access, folderId, cancellationToken);

    /// <summary>
    /// LIB-03 for guides and pages (ADR 0074): moves the item into another folder. Manage is needed on the item and the
    /// right to add to the folder. Who can see it then follows its new folder; grants on the item itself go with it.
    /// </summary>
    public async Task<FolderResult> MoveItemAsync(IItemAccess access, Guid folderId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var isPage = access.Item.Type == ItemType.Page;
        if (!access.CanManage)
        {
            return FolderResult.Refused(isPage ? l["You need Manage access to this page to move it."] : l["You need Manage access to this guide to move it."]);
        }

        if (access.FolderId == folderId)
        {
            return FolderResult.Done(folderId);
        }

        if (await permissions.GetLevelAsync(access.UserId, ItemRef.Folder(folderId), cancellationToken) == AccessLevel.None)
        {
            return FolderResult.NotFound;
        }

        if (!await permissions.CanCreateInAsync(access.UserId, folderId, cancellationToken))
        {
            return FolderResult.Refused(isPage ? l["You cannot move pages into that folder."] : l["You cannot move guides into that folder."]);
        }

        var from = access.FolderId;
        var workspaceId = access.WorkspaceId;
        var result = await FolderService.InTreeTransactionAsync(db, workspaceId, async ct =>
        {
            if (!await db.Folders.AnyAsync(f => f.Id == folderId && f.WorkspaceId == workspaceId && f.DeletedUtc == null, ct))
            {
                return FolderResult.NotFound;
            }

            switch (access)
            {
                case GuideAccess guide:
                    guide.Guide.FolderId = folderId;
                    events.Raise(new GuideMoved(guide.Guide.Id, guide.Guide.Title, from, folderId) { WorkspaceId = workspaceId, ActorUserId = access.UserId });
                    break;
                case Pages.PageAccess page:
                    page.Page.FolderId = folderId;
                    page.Page.UpdatedUtc = Now;
                    events.Raise(new PageMoved(page.Page.Id, page.Page.Title, from, folderId) { WorkspaceId = workspaceId, ActorUserId = access.UserId });
                    break;
                default:
                    throw new InvalidOperationException($"Items of type {access.Item.Type} are not moved this way.");
            }

            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return FolderResult.Done(folderId);
        }, cancellationToken);
        permissions.Forget();
        return result;
    }
}
