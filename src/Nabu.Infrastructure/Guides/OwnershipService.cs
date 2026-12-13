using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Guides;

/// <summary>COL-05: someone a guide or a page can be given to (an active editor, admin or owner of its workspace).</summary>
public sealed record OwnerCandidate(Guid UserId, string DisplayName, string? Email, WorkspaceRole Role);

/// <summary>
/// COL-05: the outcome of a transfer. <see cref="Forbidden"/> marks a refusal to someone who manages the item but may
/// not transfer it (403); other refusals are about the request (400). <see cref="Moved"/> is true when the item left
/// the previous owner's personal space for the new owner's; <see cref="PreviousOwnerLevel"/> is the access the
/// previous owner keeps through a grant (none for owners and admins, who manage everything anyway).
/// </summary>
public sealed record OwnershipResult(
    LibraryOutcome Outcome,
    string? Error = null,
    bool Forbidden = false,
    Guid? OwnerId = null,
    string? OwnerName = null,
    Guid? FolderId = null,
    bool Moved = false,
    AccessLevel? PreviousOwnerLevel = null)
{
    public static OwnershipResult NotFound { get; } = new(LibraryOutcome.NotFound);
}

/// <summary>
/// COL-05 (ADR 0041): gives a guide to another person. Its owner, and the workspace's owners and admins, may do it;
/// anyone else who manages the guide is refused. The new owner must be an active member with the Editor role or above
/// (never a Viewer, a Guest or an API key's service account). A guide in the previous owner's personal space, or in a
/// folder inside it, moves to the top of the new owner's personal space, where the previous owner could not otherwise
/// see it; a guide anywhere else stays in its folder. The previous owner keeps Edit through a grant on the guide
/// (<see cref="GrantService"/>, so the rules and the <c>access.granted</c> event are those of any grant), unless they
/// are an owner or admin of the workspace. All of it happens in one transaction with <c>item.ownership_transferred</c>
/// (audited), which also tells the new owner (COL-06). ADR 0074: a page is given away by the same code, through
/// <see cref="IItemAccess"/>, with <c>page.moved</c> when it leaves the personal space.
/// </summary>
public sealed class OwnershipService(
    NabuDbContext db,
    FolderService folders,
    GrantService grants,
    IPermissionService permissions,
    IDomainEvents events,
    IStringLocalizer l,
    ILogger<OwnershipService> logger)
{
    public const int MaxCandidates = 10;
    public const int MaxQueryLength = 100;

    /// <summary>What the previous owner keeps through a grant (capped by their role).</summary>
    public const AccessLevel PreviousOwnerKeeps = AccessLevel.Edit;

    /// <summary>
    /// Makes <paramref name="newOwnerId"/> the owner of the guide or page. <paramref name="access"/> is the actor's
    /// access to it, from the item's policy. Giving an item to its owner changes nothing and succeeds.
    /// </summary>
    public async Task<OwnershipResult> TransferAsync(IItemAccess access, Guid newOwnerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (CheckActor(access) is { } refused)
        {
            return refused;
        }

        var workspaceId = access.WorkspaceId;
        var item = access.Item;
        var result = await FolderService.InTreeTransactionAsync(db, workspaceId, async ct =>
        {
            var row = item.Type == ItemType.Page
                ? await (from p in db.Pages.AsNoTracking()
                         join f in db.Folders.AsNoTracking() on p.FolderId equals f.Id
                         where p.Id == item.Id && p.DeletedUtc == null
                         select new { p.Id, p.Title, p.OwnerId, p.FolderId, FolderPath = f.Path }).SingleOrDefaultAsync(ct)
                : await (from g in db.Guides.AsNoTracking()
                         join f in db.Folders.AsNoTracking() on g.FolderId equals f.Id
                         where g.Id == item.Id && g.DeletedUtc == null
                         select new { g.Id, g.Title, g.OwnerId, g.FolderId, FolderPath = f.Path }).SingleOrDefaultAsync(ct);
            if (row is null)
            {
                return OwnershipResult.NotFound;
            }

            // Again under the lock: someone who gave the item away a moment ago is no longer its owner.
            if (CheckActor(access, row.OwnerId) is { } late)
            {
                return late;
            }

            var newOwner = await (from m in db.WorkspaceMembers.AsNoTracking()
                                  join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                                  where m.WorkspaceId == workspaceId && m.UserId == newOwnerId && u.DeactivatedUtc == null && !u.IsServiceAccount
                                  select new { m.Role, u.DisplayName }).SingleOrDefaultAsync(ct);
            if (newOwner is null || !WorkspacePermissions.CanReceiveContent(newOwner.Role))
            {
                return new OwnershipResult(LibraryOutcome.Refused, l["The new owner must be an active editor, admin or owner of this workspace."]);
            }

            if (row.OwnerId == newOwnerId)
            {
                return new OwnershipResult(LibraryOutcome.Done, OwnerId: newOwnerId, OwnerName: newOwner.DisplayName, FolderId: row.FolderId);
            }

            // In the previous owner's personal space (or a folder inside it), nobody but them and the admins could see it.
            var personal = await db.Folders.AsNoTracking()
                .Where(f => f.WorkspaceId == workspaceId && f.Kind == FolderKind.Personal && f.OwnerUserId == row.OwnerId)
                .Select(f => f.Path)
                .SingleOrDefaultAsync(ct);
            var folderId = personal is not null && row.FolderPath.StartsWith(personal, StringComparison.Ordinal)
                ? await folders.EnsurePersonalFolderAsync(workspaceId, newOwnerId, ct)
                : row.FolderId;

            // The owner it had is part of the condition, so two transfers at once cannot both succeed from it.
            var updated = item.Type == ItemType.Page
                ? await db.Pages.Where(p => p.Id == row.Id && p.OwnerId == row.OwnerId)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.OwnerId, newOwnerId).SetProperty(p => p.FolderId, folderId), ct)
                : await db.Guides.Where(g => g.Id == row.Id && g.OwnerId == row.OwnerId)
                    .ExecuteUpdateAsync(set => set.SetProperty(g => g.OwnerId, newOwnerId).SetProperty(g => g.FolderId, folderId), ct);
            if (updated == 0)
            {
                return OwnershipResult.NotFound;
            }

            await grants.DropOwnerGrantAsync(access.UserId, workspaceId, item, row.Title, newOwnerId, ct);
            var kept = await grants.KeepPreviousOwnerAsync(access.UserId, workspaceId, item, row.Title, row.OwnerId, PreviousOwnerKeeps, ct);
            events.Raise(new OwnershipTransferred(item.Type.ToString(), row.Id, row.Title, row.OwnerId, newOwnerId) { WorkspaceId = workspaceId, ActorUserId = access.UserId });
            if (folderId != row.FolderId)
            {
                events.Raise(item.Type == ItemType.Page
                    ? new PageMoved(row.Id, row.Title, row.FolderId, folderId) { WorkspaceId = workspaceId, ActorUserId = access.UserId }
                    : new GuideMoved(row.Id, row.Title, row.FolderId, folderId) { WorkspaceId = workspaceId, ActorUserId = access.UserId });
            }

            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return new OwnershipResult(LibraryOutcome.Done, OwnerId: newOwnerId, OwnerName: newOwner.DisplayName, FolderId: folderId, Moved: folderId != row.FolderId, PreviousOwnerLevel: kept);
        }, cancellationToken);
        permissions.Forget();
        if (result.Outcome == LibraryOutcome.Done && result.OwnerId != access.OwnerId)
        {
            logger.LogInformation("{ItemType} {ItemId} given to {NewOwnerId} by {ActorId}; moved to their personal space: {Moved}", item.Type, item.Id, newOwnerId, access.UserId, result.Moved);
        }

        return result;
    }

    /// <summary>
    /// People the item could be given to whose name or email contains <paramref name="query"/>: active editors, admins
    /// and owners of its workspace other than its owner, never an API key. At most <see cref="MaxCandidates"/>.
    /// </summary>
    public async Task<(OwnershipResult Result, IReadOnlyList<OwnerCandidate> Candidates)> CandidatesAsync(IItemAccess access, string? query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (CheckActor(access) is { } refused)
        {
            return (refused, []);
        }

        var text = (query ?? string.Empty).Trim();
        if (text.Length > MaxQueryLength)
        {
            text = text[..MaxQueryLength];
        }

        var people = from m in db.WorkspaceMembers.AsNoTracking()
                     join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                     where m.WorkspaceId == access.WorkspaceId
                         && m.Role >= WorkspaceRole.Editor
                         && m.UserId != access.OwnerId
                         && u.DeactivatedUtc == null
                         && !u.IsServiceAccount
                     select new { u.Id, u.DisplayName, u.Email, m.Role };
        if (text.Length > 0)
        {
            // EF Core escapes LIKE wildcards in the parameter, so the text is matched literally.
            people = people.Where(p => p.DisplayName.Contains(text) || (p.Email != null && p.Email.Contains(text)));
        }

        var found = await people.OrderBy(p => p.DisplayName).ThenBy(p => p.Email).Take(MaxCandidates).ToListAsync(cancellationToken);
        return (new OwnershipResult(LibraryOutcome.Done), [.. found.Select(p => new OwnerCandidate(p.Id, p.DisplayName, p.Email, p.Role))]);
    }

    /// <summary>Only the item's owner (<paramref name="ownerId"/>, by default as loaded) and the workspace's owners and admins give an item away.</summary>
    private OwnershipResult? CheckActor(IItemAccess access, Guid? ownerId = null) =>
        (ownerId ?? access.OwnerId) == access.UserId || access.Role >= WorkspaceRole.Admin
            ? null
            : new OwnershipResult(LibraryOutcome.Refused, access.Item.Type == ItemType.Page
                ? l["Only the page's owner or a workspace owner or admin can transfer it."]
                : l["Only the guide's owner or a workspace owner or admin can transfer it."], Forbidden: true);
}
