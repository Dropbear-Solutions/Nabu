using Microsoft.EntityFrameworkCore;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Permissions;

/// <summary>Where a folder sits in the tree: what a move into it needs to know.</summary>
public sealed record FolderPlace(Guid Id, string Path, string? BoundaryPath);

/// <summary>LIB-03: folders. This release adds personal spaces; the folder tree and its commands come with LIB-03's UI.</summary>
public sealed class FolderService(NabuDbContext db, TimeProvider time)
{
    public const string PersonalName = "Personal";

    /// <summary>
    /// ADR 0025: the person's personal space in the workspace (Restricted, managed by them), created on first use.
    /// Guides someone makes go here until they choose a folder, so nobody else sees them unless they share them.
    /// Safe to call from two requests at once: one folder is made.
    /// </summary>
    public async Task<Guid> EnsurePersonalFolderAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        if (await FindPersonalAsync(workspaceId, userId, cancellationToken) is { } existing)
        {
            return existing;
        }

        var id = Guid.CreateVersion7();
        var path = Folder.PathFor(null, id);
        var now = time.GetUtcNow().UtcDateTime;

        // Written with SQL rather than the change tracker, so it never saves anything else the caller has pending.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            IF NOT EXISTS (SELECT 1 FROM [Folders] WITH (UPDLOCK, HOLDLOCK) WHERE [WorkspaceId] = {workspaceId} AND [Kind] = 1 AND [OwnerUserId] = {userId})
            BEGIN
                INSERT INTO [Folders] ([Id], [WorkspaceId], [ParentId], [Name], [Path], [BoundaryPath], [Kind], [OwnerUserId], [IsRestricted], [RequiredApprovals], [CreatedUtc], [CreatedByUserId])
                VALUES ({id}, {workspaceId}, NULL, {PersonalName}, {path}, {path}, 1, {userId}, 1, 0, {now}, {userId});
                INSERT INTO [Grants] ([Id], [WorkspaceId], [ItemType], [ItemId], [PrincipalType], [PrincipalId], [Level], [CreatedByUserId], [CreatedUtc])
                VALUES ({Guid.CreateVersion7()}, {workspaceId}, 0, {id}, 0, {userId}, {(int)AccessLevel.Manage}, {userId}, {now});
            END
            COMMIT TRANSACTION;
            """,
            cancellationToken);
        return await FindPersonalAsync(workspaceId, userId, cancellationToken)
            ?? throw new InvalidOperationException("The personal folder could not be created.");
    }

    /// <summary>
    /// ADR 0026 and 0031: every change to the shape of a workspace's folder tree (moving, deleting, restoring or purging
    /// folders) takes this lock for the rest of its transaction, so two of them never rewrite the same paths at once.
    /// </summary>
    internal static Task LockTreeAsync(NabuDbContext db, Guid workspaceId, CancellationToken cancellationToken)
    {
        var resource = "nabu-folders-" + workspaceId.ToString("N");
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
            IF @result < 0 THROW 51000, 'The folder tree is busy; try again.', 1;
            """,
            cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a transaction holding the workspace's folder-tree lock, retried as a whole on
    /// transient failures. <paramref name="work"/> saves with <c>acceptAllChangesOnSuccess: false</c>; staged changes
    /// and events are accepted only once the transaction has committed.
    /// </summary>
    internal static async Task<T> InTreeTransactionAsync<T>(NabuDbContext db, Guid workspaceId, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockTreeAsync(db, workspaceId, ct);
            var value = await work(ct);
            await transaction.CommitAsync(ct);
            return value;
        }, cancellationToken);
        db.ChangeTracker.AcceptAllChanges();
        return result;
    }

    /// <summary>
    /// ADR 0026: moves a folder with everything below it under <paramref name="newParent"/> (null for the top level),
    /// rewriting the paths and Restricted boundaries of the whole subtree in one statement. The caller checks
    /// permissions, holds <see cref="LockTreeAsync"/> in a transaction, and makes sure the move keeps within
    /// <see cref="Folder.MaxDepth"/> and does not put a folder inside itself.
    /// </summary>
    internal static async Task MoveSubtreeAsync(NabuDbContext db, Guid workspaceId, Guid folderId, string oldPath, FolderPlace? newParent, CancellationToken cancellationToken)
    {
        var newPath = Folder.PathFor(newParent?.Path, folderId);
        var subtree = oldPath + "%";
        var start = oldPath.Length + 1;

        // Boundaries inside the subtree move with it; a folder whose boundary was above the moved folder now has the
        // new parent's (the nearest Restricted folder at or above the new place, or none).
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE [Folders]
            SET [BoundaryPath] = CASE WHEN [BoundaryPath] LIKE {subtree} THEN {newPath} + SUBSTRING([BoundaryPath], {start}, {Folder.PathMaxLength}) ELSE {newParent?.BoundaryPath} END,
                [Path] = {newPath} + SUBSTRING([Path], {start}, {Folder.PathMaxLength})
            WHERE [WorkspaceId] = {workspaceId} AND [Path] LIKE {subtree};
            UPDATE [Folders] SET [ParentId] = {newParent?.Id} WHERE [Id] = {folderId};
            """,
            cancellationToken);
    }

    private Task<Guid?> FindPersonalAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken) =>
        db.Folders.AsNoTracking()
            .Where(f => f.WorkspaceId == workspaceId && f.Kind == FolderKind.Personal && f.OwnerUserId == userId)
            .Select(f => (Guid?)f.Id)
            .SingleOrDefaultAsync(cancellationToken);
}
