using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using OpenIddict.Abstractions;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>USR-08: a member deactivated in a workspace, for the members page.</summary>
public sealed record DeactivatedMemberView(Guid UserId, string DisplayName, string Email, WorkspaceRole Role, DateTime DeactivatedUtc);

/// <summary>
/// USR-08: what a deactivation did. <see cref="AccountDeactivated"/> is true when it was the person's last workspace, so
/// they can no longer sign in at all.
/// </summary>
public sealed record DeactivationOutcome(string DisplayName, string ReceiverName, bool AccountDeactivated, int Guides, int Folders);

/// <summary>USR-08: what a reactivation did. <see cref="AccountReactivated"/> is true when the person can sign in again.</summary>
public sealed record ReactivationOutcome(string DisplayName, bool AccountReactivated);

/// <summary>SEC-12 (ADR 0075): what signing a member out did: how many browser sessions ended.</summary>
public sealed record SignOutOutcome(string DisplayName, int Sessions);

/// <summary>
/// USR-08 (ADR 0035): deactivating a member of a workspace, and reactivating them. Deactivation ends the person's access
/// to the workspace at once (the <see cref="QueryFilters.ActiveMembers"/> filter makes their membership count as none
/// everywhere) and gives their content to an active Editor, Admin or Owner, in one transaction: their guides, their
/// personal space (moved into the receiver's as a Restricted folder named after them) and the grants that come with
/// their content. Shares and team memberships they had end, and so do invitations they sent and bulk actions they
/// started. When it was their last active membership on the server, their account is deactivated too: no sign-in of
/// any kind, and their extension tokens are revoked. Owners and Admins do it, under the rules of every member change:
/// an Admin never touches an Owner, nobody changes themselves, and a workspace keeps an active owner.
/// </summary>
public sealed class MemberDeactivationService(
    NabuDbContext db,
    FolderService folders,
    IPermissionService permissions,
    BulkActionService bulkActions,
    IBulkActionNotifier bulkNotifier,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens,
    IDomainEvents events,
    ISignInsEnded signIns,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<MemberDeactivationService> logger)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The members deactivated in the workspace, the most recently deactivated first.</summary>
    public async Task<IReadOnlyList<DeactivatedMemberView>> GetDeactivatedMembersAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        await (from m in db.WorkspaceMembers.IncludingDeactivated()
               join u in db.Users on m.UserId equals u.Id
               where m.WorkspaceId == workspaceId && m.DeactivatedUtc != null && !u.IsServiceAccount
               orderby m.DeactivatedUtc descending, u.DisplayName
               select new DeactivatedMemberView(u.Id, u.DisplayName, u.Email ?? string.Empty, m.Role, m.DeactivatedUtc!.Value)).ToListAsync(cancellationToken);

    /// <summary>
    /// Deactivates <paramref name="userId"/> in the workspace and gives their content to <paramref name="receiverId"/>,
    /// an active member with the Editor role or above (possibly the actor).
    /// </summary>
    public async Task<OperationResult<DeactivationOutcome>> DeactivateAsync(Guid workspaceId, Guid actorId, Guid userId, Guid receiverId, CancellationToken cancellationToken)
    {
        if (actorId == userId)
        {
            return OperationResult<DeactivationOutcome>.Fail(l["You can't change your own membership. Ask another owner or admin."]);
        }

        if (receiverId == userId)
        {
            return OperationResult<DeactivationOutcome>.Fail(l["Choose someone else to receive their guides and personal space."]);
        }

        var result = await FolderService.InTreeTransactionAsync(db, workspaceId, async ct =>
        {
            // The memberships stay locked until the end, so concurrent member changes see this one whole.
            var owners = await WorkspaceService.CountActiveOwnersAsync(db, workspaceId, ct);
            // SEC-08 (ADR 0037): an API key's service account is not a member here: it can be neither deactivated nor a receiver.
            var people = await (from m in db.WorkspaceMembers.IncludingDeactivated()
                                join u in db.Users on m.UserId equals u.Id
                                where m.WorkspaceId == workspaceId && (m.UserId == actorId || m.UserId == userId || m.UserId == receiverId) && !u.IsServiceAccount
                                select new Person(m.UserId, m.Role, m.DeactivatedUtc != null, u.DisplayName, u.Email ?? string.Empty)).ToListAsync(ct);
            var actor = people.SingleOrDefault(p => p.UserId == actorId && !p.Deactivated);
            var target = people.SingleOrDefault(p => p.UserId == userId);
            var receiver = people.SingleOrDefault(p => p.UserId == receiverId && !p.Deactivated);
            if (Refusal(actor, target, receiver, owners) is { } refusal)
            {
                return OperationResult<DeactivationOutcome>.Fail(refusal);
            }

            var now = Now;
            await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId && m.UserId == userId)
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.DeactivatedUtc, now), ct);

            var personal = await db.Folders.AsNoTracking()
                .Where(f => f.WorkspaceId == workspaceId && f.Kind == FolderKind.Personal && f.OwnerUserId == userId)
                .Select(f => new FolderPlace(f.Id, f.Path, f.BoundaryPath))
                .SingleOrDefaultAsync(ct);
            var (transferred, removed) = await HandOverGrantsAsync(workspaceId, userId, receiverId, personal?.Path, ct);
            var guides = await db.Guides.Where(g => g.WorkspaceId == workspaceId && g.OwnerId == userId)
                .ExecuteUpdateAsync(set => set.SetProperty(g => g.OwnerId, receiverId), ct);

            // PAG-01 (ADR 0059): their pages go with their guides.
            var pages = await db.Pages.Where(p => p.WorkspaceId == workspaceId && p.OwnerId == userId)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.OwnerId, receiverId), ct);
            var moved = personal is null ? 0 : await HandOverPersonalSpaceAsync(workspaceId, target!, receiverId, actorId, personal, now, ct);
            var teams = await db.TeamMembers
                .Where(m => m.UserId == userId && db.Teams.Any(t => t.Id == m.TeamId && t.WorkspaceId == workspaceId))
                .ExecuteDeleteAsync(ct);

            // A recording whose guide is still being generated becomes the receiver's guide rather than failing.
            var recordings = await db.Recordings
                .Where(r => r.WorkspaceId == workspaceId && r.UserId == userId && r.Status == RecordingStatus.Generating)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.UserId, receiverId), ct);
            var invitations = await WithdrawInvitationsAsync(workspaceId, userId, actorId, now, ct);

            // The filter now leaves this membership out: any other is active.
            var accountDeactivated = !await db.WorkspaceMembers.AnyAsync(m => m.UserId == userId, ct);
            if (accountDeactivated)
            {
                await DeactivateAccountAsync(userId, now, ct);
            }

            // SEC-08 (ADR 0037): their personal access tokens limited to this workspace (all of them, when the account goes)
            // are revoked, so they show as such and never work again, even after a reactivation.
            var tokens = await ApiTokenService.RevokePersonalTokensAsync(db, userId, accountDeactivated ? null : workspaceId, now, ct);

            events.Raise(new MemberDeactivated(userId, target!.Role.ToString(), receiverId, new Dictionary<string, string>
            {
                ["guides"] = Count(guides),
                ["pages"] = Count(pages),
                ["personalSpaceId"] = personal?.Id.ToString() ?? "none",
                ["folders"] = Count(moved),
                ["grantsTransferred"] = Count(transferred),
                ["grantsRemoved"] = Count(removed),
                ["teamsLeft"] = Count(teams),
                ["recordings"] = Count(recordings),
                ["invitationsWithdrawn"] = Count(invitations),
                ["tokensRevoked"] = Count(tokens),
                ["account"] = accountDeactivated ? MemberDeactivated.AccountDeactivated : MemberDeactivated.AccountActive,
            })
            { WorkspaceId = workspaceId, ActorUserId = actorId });
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            return OperationResult<DeactivationOutcome>.Ok(new DeactivationOutcome(target.DisplayName, receiver!.DisplayName, accountDeactivated, guides, moved));
        }, cancellationToken);
        permissions.Forget();
        if (!result.Succeeded)
        {
            return result;
        }

        logger.LogInformation(
            "Member {UserId} of workspace {WorkspaceId} deactivated by {ActorId}; {Guides} guides and {Folders} folders went to {ReceiverId}; account deactivated: {AccountDeactivated}",
            userId,
            workspaceId,
            actorId,
            result.Value!.Guides,
            result.Value.Folders,
            receiverId,
            result.Value.AccountDeactivated);
        await StopBulkActionsAsync(workspaceId, userId);
        if (result.Value.AccountDeactivated)
        {
            await signIns.EndedAsync(userId, CancellationToken.None);
        }

        return result;
    }

    /// <summary>
    /// Gives a deactivated member their membership back, with the role they had; their account too if it had been
    /// deactivated with it. Their content stays with whoever received it, and they start without shares or teams.
    /// </summary>
    public async Task<OperationResult<ReactivationOutcome>> ReactivateAsync(Guid workspaceId, Guid actorId, Guid userId, CancellationToken cancellationToken)
    {
        if (actorId == userId)
        {
            return OperationResult<ReactivationOutcome>.Fail(l["You can't change your own membership. Ask another owner or admin."]);
        }

        var result = await db.InTransactionAsync(async ct =>
        {
            // Taken for its lock: the memberships stay locked until the end, as for every member change.
            await WorkspaceService.CountActiveOwnersAsync(db, workspaceId, ct);
            var people = await (from m in db.WorkspaceMembers.IncludingDeactivated()
                                join u in db.Users on m.UserId equals u.Id
                                where m.WorkspaceId == workspaceId && (m.UserId == actorId || m.UserId == userId) && !u.IsServiceAccount
                                select new Person(m.UserId, m.Role, m.DeactivatedUtc != null, u.DisplayName, u.Email ?? string.Empty)).ToListAsync(ct);
            var actor = people.SingleOrDefault(p => p.UserId == actorId && !p.Deactivated);
            var target = people.SingleOrDefault(p => p.UserId == userId);
            if (actor is null || !WorkspacePermissions.CanManageMembers(actor.Role))
            {
                return OperationResult<ReactivationOutcome>.Fail(l["You don't have permission to manage members."]);
            }

            if (target is not { Deactivated: true })
            {
                return OperationResult<ReactivationOutcome>.Fail(l["That person is not deactivated in this workspace."]);
            }

            if (!WorkspacePermissions.CanManage(actor.Role, target.Role))
            {
                return OperationResult<ReactivationOutcome>.Fail(l["Only an owner can change another owner."]);
            }

            await db.WorkspaceMembers.IncludingDeactivated()
                .Where(m => m.WorkspaceId == workspaceId && m.UserId == userId)
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.DeactivatedUtc, (DateTime?)null), ct);
            var account = await db.Users.Where(u => u.Id == userId && u.DeactivatedUtc != null)
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.DeactivatedUtc, (DateTime?)null), ct) == 1;
            events.Raise(new MemberReactivated(userId, target.Role.ToString(), account ? MemberReactivated.AccountReactivated : MemberDeactivated.AccountActive)
            {
                WorkspaceId = workspaceId,
                ActorUserId = actorId,
            });
            return OperationResult<ReactivationOutcome>.Ok(new ReactivationOutcome(target.DisplayName, account));
        }, cancellationToken);
        permissions.Forget();
        if (result.Succeeded)
        {
            logger.LogInformation("Member {UserId} of workspace {WorkspaceId} reactivated by {ActorId}; account reactivated: {AccountReactivated}", userId, workspaceId, actorId, result.Value!.AccountReactivated);
        }

        return result;
    }

    /// <summary>
    /// SEC-12 (ADR 0075): signs <paramref name="userId"/> out of every browser and browser extension without deactivating
    /// them, for example after a lost laptop: their sessions are deleted (each browser is signed out at its next request),
    /// a new security stamp keeps any older cookie out, and their extension authorizations and tokens are revoked (refresh
    /// tokens with them). A sign-in is to the server, not to a workspace, so this ends their sign-ins everywhere; they can
    /// sign in again at once. Personal access tokens are not sign-ins and stay. The rules of every member change apply:
    /// Owners and Admins do it, an Admin never to an Owner, and nobody to themselves (their Sessions page does that).
    /// </summary>
    public async Task<OperationResult<SignOutOutcome>> SignOutAsync(Guid workspaceId, Guid actorId, Guid userId, CancellationToken cancellationToken)
    {
        if (actorId == userId)
        {
            return OperationResult<SignOutOutcome>.Fail(l["To sign yourself out everywhere, use your Sessions page."]);
        }

        var result = await db.InTransactionAsync(async ct =>
        {
            var people = await (from m in db.WorkspaceMembers
                                join u in db.Users on m.UserId equals u.Id
                                where m.WorkspaceId == workspaceId && (m.UserId == actorId || m.UserId == userId) && !u.IsServiceAccount
                                select new Person(m.UserId, m.Role, false, u.DisplayName, u.Email ?? string.Empty)).ToListAsync(ct);
            var actor = people.SingleOrDefault(p => p.UserId == actorId);
            var target = people.SingleOrDefault(p => p.UserId == userId);
            if (actor is null || !WorkspacePermissions.CanManageMembers(actor.Role))
            {
                return OperationResult<SignOutOutcome>.Fail(l["You don't have permission to manage members."]);
            }

            if (target is null)
            {
                return OperationResult<SignOutOutcome>.Fail(l["That person is not a member of this workspace."]);
            }

            if (!WorkspacePermissions.CanManage(actor.Role, target.Role))
            {
                return OperationResult<SignOutOutcome>.Fail(l["Only an owner can change another owner."]);
            }

            await db.Users.Where(u => u.Id == userId)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString())
                        .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()),
                    ct);
            var sessions = await UserSessionService.EndAllAsync(db, userId, keep: null, ct);
            var subject = userId.ToString();
            await authorizations.RevokeBySubjectAsync(subject, ct);
            await tokens.RevokeBySubjectAsync(subject, ct);
            events.Raise(new MemberSignedOut(userId, target.Role.ToString(), sessions) { WorkspaceId = workspaceId, ActorUserId = actorId });
            return OperationResult<SignOutOutcome>.Ok(new SignOutOutcome(target.DisplayName, sessions));
        }, cancellationToken);
        if (result.Succeeded)
        {
            logger.LogInformation("User {UserId} signed out of every browser and extension by {ActorId} of workspace {WorkspaceId}; {Sessions} sessions ended", userId, actorId, workspaceId, result.Value!.Sessions);
            await signIns.EndedAsync(userId, CancellationToken.None);
        }

        return result;
    }

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Why the deactivation may not happen, or null. The rules of every member change, and a receiver who can own guides.</summary>
    private string? Refusal(Person? actor, Person? target, Person? receiver, int owners)
    {
        if (actor is null || !WorkspacePermissions.CanManageMembers(actor.Role))
        {
            return l["You don't have permission to manage members."];
        }

        if (target is null)
        {
            return l["That person is not a member of this workspace."];
        }

        if (target.Deactivated)
        {
            return l["{0} is already deactivated.", target.DisplayName];
        }

        if (!WorkspacePermissions.CanManage(actor.Role, target.Role))
        {
            return l["Only an owner can change another owner."];
        }

        if (target.Role == WorkspaceRole.Owner && owners <= 1)
        {
            return l["A workspace needs at least one owner."];
        }

        return receiver is null || !WorkspacePermissions.CanReceiveContent(receiver.Role)
            ? l["Choose an active editor, admin or owner of this workspace to receive their guides and personal space."].Value
            : null;
    }

    /// <summary>
    /// The person's grants in the workspace. Those that come with their content go to the receiver, merged with what the
    /// receiver has (the higher level wins): grants on their personal space and anything in it (guides and pages), and Manage on folders
    /// they made (ADR 0026: the folder's equivalent of owning a guide). The rest, shares and grants others gave them,
    /// end: they are access, not content, and someone reactivated starts without them. Returns how many of each.
    /// </summary>
    private async Task<(int Transferred, int Removed)> HandOverGrantsAsync(Guid workspaceId, Guid userId, Guid receiverId, string? personalPath, CancellationToken ct)
    {
        var theirs = db.Grants.Where(g => g.WorkspaceId == workspaceId && g.PrincipalType == PrincipalType.User && g.PrincipalId == userId);
        var content = await theirs
            .Where(g => g.ItemType == ItemType.Folder && g.Level == AccessLevel.Manage && db.Folders.Any(f => f.Id == g.ItemId && f.CreatedByUserId == userId))
            .Select(g => new HeldGrant(g.Id, g.ItemType, g.ItemId, g.Level))
            .ToListAsync(ct);
        if (personalPath is not null)
        {
            content.AddRange(await theirs
                .Where(g => (g.ItemType == ItemType.Folder && db.Folders.Any(f => f.Id == g.ItemId && f.Path.StartsWith(personalPath)))
                    || (g.ItemType == ItemType.Guide && db.Guides.Any(x => x.Id == g.ItemId && db.Folders.Any(f => f.Id == x.FolderId && f.Path.StartsWith(personalPath))))
                    || (g.ItemType == ItemType.Page && db.Pages.Any(x => x.Id == g.ItemId && db.Folders.Any(f => f.Id == x.FolderId && f.Path.StartsWith(personalPath)))))
                .Select(g => new HeldGrant(g.Id, g.ItemType, g.ItemId, g.Level))
                .ToListAsync(ct));
        }

        content = [.. content.DistinctBy(g => g.Id)];
        var itemIds = content.Select(g => g.ItemId).Distinct().ToList();
        var receivers = itemIds.Count == 0
            ? []
            : await db.Grants.AsNoTracking()
                .Where(g => g.PrincipalType == PrincipalType.User && g.PrincipalId == receiverId && itemIds.Contains(g.ItemId))
                .Select(g => new HeldGrant(g.Id, g.ItemType, g.ItemId, g.Level))
                .ToListAsync(ct);
        var repoint = new List<Guid>();
        var raise = new Dictionary<AccessLevel, List<Guid>>();
        foreach (var grant in content)
        {
            var existing = receivers.FirstOrDefault(r => r.ItemType == grant.ItemType && r.ItemId == grant.ItemId);
            if (existing is null)
            {
                repoint.Add(grant.Id);
            }
            else if (grant.Level > existing.Level)
            {
                if (!raise.TryGetValue(grant.Level, out var ids))
                {
                    ids = [];
                    raise[grant.Level] = ids;
                }

                ids.Add(existing.Id);
            }
        }

        if (repoint.Count > 0)
        {
            await db.Grants.Where(g => repoint.Contains(g.Id)).ExecuteUpdateAsync(set => set.SetProperty(g => g.PrincipalId, receiverId), ct);
        }

        foreach (var (level, ids) in raise)
        {
            await db.Grants.Where(g => ids.Contains(g.Id)).ExecuteUpdateAsync(set => set.SetProperty(g => g.Level, level), ct);
        }

        // Left: the grants merged into the receiver's, and the person's access that ends with the membership.
        var deleted = await theirs.ExecuteDeleteAsync(ct);
        return (content.Count, deleted - (content.Count - repoint.Count));
    }

    /// <summary>
    /// ADR 0025 and 0026: the person's personal space becomes an ordinary Restricted folder named after them, moved with
    /// everything in it into the receiver's personal space, so it stays as private as it was: only grants inside it
    /// count there, and the receiver manages it. Personal spaces are one per person, so the person gets a new, empty
    /// one if they come back. If the move would nest folders deeper than allowed, the folder stays at the top level.
    /// Returns how many folders moved (the space included).
    /// </summary>
    private async Task<int> HandOverPersonalSpaceAsync(Guid workspaceId, Person person, Guid receiverId, Guid actorId, FolderPlace personal, DateTime now, CancellationToken ct)
    {
        var subtree = db.Folders.Where(f => f.WorkspaceId == workspaceId && f.Path.StartsWith(personal.Path));
        var count = await subtree.CountAsync(ct);
        var deepest = await subtree.OrderByDescending(f => f.Path.Length).Select(f => f.Path).FirstAsync(ct);
        var receiverSpace = await folders.EnsurePersonalFolderAsync(workspaceId, receiverId, ct);
        var place = await db.Folders.AsNoTracking()
            .Where(f => f.Id == receiverSpace)
            .Select(f => new FolderPlace(f.Id, f.Path, f.BoundaryPath))
            .SingleAsync(ct);
        var name = Folder.CleanName(person.DisplayName) ?? Folder.CleanName(person.Email) ?? FolderService.PersonalName;
        await db.Folders.Where(f => f.Id == personal.Id)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(f => f.Kind, FolderKind.Shared)
                    .SetProperty(f => f.OwnerUserId, (Guid?)null)
                    .SetProperty(f => f.Name, name),
                ct);
        if (Folder.DepthOf(place.Path) + 1 + Folder.DepthOf(deepest) - Folder.DepthOf(personal.Path) <= Folder.MaxDepth)
        {
            await FolderService.MoveSubtreeAsync(db, workspaceId, personal.Id, personal.Path, place, ct);
            events.Raise(new FolderMoved(personal.Id, name, FromParentId: null, place.Id) { WorkspaceId = workspaceId, ActorUserId = actorId });
        }

        // The receiver manages it even if the person's own grant on their space had gone (the higher level wins).
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            MERGE [Grants] WITH (HOLDLOCK) AS t
            USING (SELECT {(int)ItemType.Folder} AS [ItemType], {personal.Id} AS [ItemId], {(int)PrincipalType.User} AS [PrincipalType], {receiverId} AS [PrincipalId]) AS s
            ON t.[ItemType] = s.[ItemType] AND t.[ItemId] = s.[ItemId] AND t.[PrincipalType] = s.[PrincipalType] AND t.[PrincipalId] = s.[PrincipalId]
            WHEN MATCHED AND t.[Level] < {(int)AccessLevel.Manage} THEN UPDATE SET [Level] = {(int)AccessLevel.Manage}
            WHEN NOT MATCHED THEN INSERT ([Id], [WorkspaceId], [ItemType], [ItemId], [PrincipalType], [PrincipalId], [Level], [CreatedByUserId], [CreatedUtc])
                VALUES ({Guid.CreateVersion7()}, {workspaceId}, {(int)ItemType.Folder}, {personal.Id}, {(int)PrincipalType.User}, {receiverId}, {(int)AccessLevel.Manage}, {actorId}, {now});
            """,
            ct);
        return count;
    }

    /// <summary>
    /// USR-04: pending invitations the person sent to the workspace are withdrawn. An invitation lets someone in on the
    /// inviter's authority, which ends here; another admin can send it again.
    /// </summary>
    private async Task<int> WithdrawInvitationsAsync(Guid workspaceId, Guid userId, Guid actorId, DateTime now, CancellationToken ct)
    {
        var pending = await db.Invitations
            .Where(i => i.WorkspaceId == workspaceId && i.InvitedByUserId == userId && i.AcceptedUtc == null && i.RevokedUtc == null && i.ExpiresUtc > now)
            .Select(i => i.Id)
            .ToListAsync(ct);
        if (pending.Count > 0)
        {
            await db.Invitations.Where(i => pending.Contains(i.Id)).ExecuteUpdateAsync(set => set.SetProperty(i => i.RevokedUtc, now), ct);
            foreach (var id in pending)
            {
                events.Raise(new InvitationRevoked(id) { WorkspaceId = workspaceId, ActorUserId = actorId });
            }
        }

        return pending.Count;
    }

    /// <summary>
    /// The person has no active membership left: no sign-in of any kind from now on. Their sessions are deleted (SEC-12,
    /// ADR 0038), so every browser is signed out at once, and a new security stamp keeps any session from before out
    /// for good (after a reactivation they sign in again). Revoking their extension authorizations and tokens stops
    /// access tokens at their next use (authorization entries are checked on every request).
    /// </summary>
    private async Task DeactivateAccountAsync(Guid userId, DateTime now, CancellationToken ct)
    {
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(u => u.DeactivatedUtc, now)
                    .SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString())
                    .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()),
                ct);
        await UserSessionService.EndAllAsync(db, userId, keep: null, ct);
        var subject = userId.ToString();
        await authorizations.RevokeBySubjectAsync(subject, ct);
        await tokens.RevokeBySubjectAsync(subject, ct);
    }

    /// <summary>
    /// LIB-09 (ADR 0032): bulk actions the person started in the workspace stop, as a stuck one does (what they did stays
    /// done; the report says the rest was left). They could do nothing more anyway: each guide is checked when reached.
    /// </summary>
    private async Task StopBulkActionsAsync(Guid workspaceId, Guid userId)
    {
        var running = await db.BulkActions.AsNoTracking()
            .Where(a => a.WorkspaceId == workspaceId && a.RequestedByUserId == userId && (a.Status == BulkActionStatus.Queued || a.Status == BulkActionStatus.Running))
            .ToListAsync(CancellationToken.None);
        foreach (var action in running)
        {
            if (await bulkActions.FinishAsync(action, BulkActionStatus.Failed, BulkActionService.GenericFailure, null, null))
            {
                await bulkNotifier.BulkActionChangedAsync(action, CancellationToken.None);
            }

            if (action.Action == BulkActionKind.Export)
            {
                await bulkActions.DeletePartsAsync(action.Id, CancellationToken.None);
            }
        }
    }

    private sealed record Person(Guid UserId, WorkspaceRole Role, bool Deactivated, string DisplayName, string Email);

    private sealed record HeldGrant(Guid Id, ItemType ItemType, Guid ItemId, AccessLevel Level);
}
