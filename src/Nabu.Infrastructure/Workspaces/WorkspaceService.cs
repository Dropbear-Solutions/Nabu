using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Common;
using Nabu.Core.Email;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Email;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Workspaces;

/// <param name="Slug">USR-11 (ADR 0034): the workspace's name in addresses; empty until it has been given one (WorkspaceSlugs).</param>
/// <param name="RequiresTwoFactor">SEC-03 (ADR 0036): members who sign in with a password must set up two-factor sign-in to enter it.</param>
public sealed record MembershipInfo(Guid WorkspaceId, string WorkspaceName, WorkspaceRole Role, DateTime JoinedUtc, string Slug = "", bool RequiresTwoFactor = false);

public sealed record MemberView(Guid UserId, string DisplayName, string Email, WorkspaceRole Role, DateTime JoinedUtc);

/// <summary>
/// ADM-03 (ADR 0044 and 0075): a workspace's sharing policies: links for anyone, guests, a password on links anyone
/// can open, and the most days a link works (null for no limit).
/// </summary>
public sealed record SharingPolicy(bool AllowPublicLinks, bool AllowGuests, bool RequirePublicLinkPassword = false, int? MaxLinkExpiryDays = null);

public sealed record InvitationView(Guid Id, string Email, WorkspaceRole Role, string InvitedBy, DateTime CreatedUtc, DateTime ExpiresUtc);

public enum InvitationState
{
    Pending,
    Expired,
    Accepted,
    Revoked,
}

public sealed record InvitationDetails(
    Guid Id,
    Guid WorkspaceId,
    string WorkspaceName,
    string Email,
    string NormalizedEmail,
    WorkspaceRole Role,
    string InvitedBy,
    DateTime ExpiresUtc,
    InvitationState State);

/// <summary>
/// USR-02 to USR-04: workspaces, members, roles and invitations. Every command re-checks the actor's role, so the
/// pages' authorisation policies are a second line of defence rather than the only one.
/// </summary>
public sealed class WorkspaceService(
    NabuDbContext db,
    IEmailQueue email,
    IPublicUrls urls,
    ILookupNormalizer normalizer,
    IDomainEvents events,
    TimeProvider time,
    IStringLocalizer l,
    Microsoft.Extensions.Options.IOptions<Analytics.AnalyticsOptions> analyticsOptions,
    ILogger<WorkspaceService> logger)
{
    private static readonly EmailAddressAttribute EmailFormat = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Stages a new workspace with <paramref name="ownerId"/> as Owner. The caller saves.</summary>
    public Workspace StageWorkspace(string name, Guid ownerId, string? entraTenantId = null)
    {
        var workspace = new Workspace { Name = CleanName(name), EntraTenantId = EntraTenants.Normalize(entraTenantId), CreatedUtc = Now };
        db.Workspaces.Add(workspace);
        db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = workspace.Id, UserId = ownerId, Role = WorkspaceRole.Owner, JoinedUtc = Now });
        events.Raise(new WorkspaceCreated(workspace.Name) { WorkspaceId = workspace.Id, ActorUserId = ownerId });
        events.Raise(new MemberJoined(ownerId, nameof(WorkspaceRole.Owner), MemberJoined.ViaCreation) { WorkspaceId = workspace.Id, ActorUserId = ownerId });
        return workspace;
    }

    public async Task<IReadOnlyList<MembershipInfo>> GetMembershipsAsync(Guid userId, CancellationToken cancellationToken) =>
        await (from m in db.WorkspaceMembers
               join w in db.Workspaces on m.WorkspaceId equals w.Id
               where m.UserId == userId && m.DeactivatedUtc == null
               orderby m.JoinedUtc
               select new MembershipInfo(w.Id, w.Name, m.Role, m.JoinedUtc, w.Slug ?? string.Empty, w.RequireTwoFactor)).ToListAsync(cancellationToken);

    public async Task<WorkspaceRole?> GetRoleAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken) =>
        await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId && m.UserId == userId)
            .Select(m => (WorkspaceRole?)m.Role).SingleOrDefaultAsync(cancellationToken);

    public Task<Workspace?> FindWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.Workspaces.SingleOrDefaultAsync(w => w.Id == workspaceId, cancellationToken);

    /// <summary>The people who are members, by role then name. SEC-08: API keys' service accounts are listed with the keys instead.</summary>
    public async Task<IReadOnlyList<MemberView>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        await (from m in db.WorkspaceMembers
               join u in db.Users on m.UserId equals u.Id
               where m.WorkspaceId == workspaceId && !u.IsServiceAccount
               orderby m.Role descending, u.DisplayName
               select new MemberView(u.Id, u.DisplayName, u.Email ?? string.Empty, m.Role, m.JoinedUtc)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<InvitationView>> GetPendingInvitationsAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var now = Now;
        return await (from i in db.Invitations
                      join u in db.Users on i.InvitedByUserId equals u.Id
                      where i.WorkspaceId == workspaceId && i.AcceptedUtc == null && i.RevokedUtc == null && i.ExpiresUtc > now
                      orderby i.CreatedUtc descending
                      select new InvitationView(i.Id, i.Email, i.Role, u.DisplayName, i.CreatedUtc, i.ExpiresUtc)).ToListAsync(cancellationToken);
    }

    /// <summary>USR-04: invites <paramref name="emailAddress"/> and queues the invitation email (7-day expiry).</summary>
    public async Task<OperationResult> InviteAsync(Guid workspaceId, Guid actorId, string emailAddress, WorkspaceRole role, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageMembers(actor.Value.Role) || !WorkspacePermissions.CanGrant(actor.Value.Role, role))
        {
            return OperationResult.Fail(l["You don't have permission to invite people with that role."]);
        }

        var address = (emailAddress ?? string.Empty).Trim();
        if (address.Length is 0 or > Invitation.EmailMaxLength || !EmailFormat.IsValid(address))
        {
            return OperationResult.Fail(l["Enter a valid email address."]);
        }

        // ADM-03 (ADR 0044).
        if (role == WorkspaceRole.Guest && !await db.Workspaces.AnyAsync(w => w.Id == workspaceId && w.AllowGuests, cancellationToken))
        {
            return OperationResult.Fail(l["This workspace does not allow guests. An owner or admin can allow them in the workspace settings."]);
        }

        var normalized = normalizer.NormalizeEmail(address);
        var existing = await (from m in db.WorkspaceMembers.IncludingDeactivated()
                              join u in db.Users on m.UserId equals u.Id
                              where m.WorkspaceId == workspaceId && u.NormalizedEmail == normalized
                              select new { Deactivated = m.DeactivatedUtc != null }).SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            // USR-08 (ADR 0035): an invitation never brings a deactivated member back; reactivating them does.
            return OperationResult.Fail(existing.Deactivated
                ? l["{0} is deactivated in this workspace. Reactivate them from the list of deactivated members.", address]
                : l["{0} is already a member of this workspace.", address]);
        }

        var now = Now;
        await db.Invitations
            .Where(i => i.WorkspaceId == workspaceId && i.NormalizedEmail == normalized && i.AcceptedUtc == null && i.RevokedUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.RevokedUtc, now), cancellationToken);

        var (token, hash) = SecretTokens.Create();
        var invitation = new Invitation
        {
            WorkspaceId = workspaceId,
            Email = address,
            NormalizedEmail = normalized,
            Role = role,
            TokenHash = hash,
            InvitedByUserId = actorId,
            CreatedUtc = now,
            ExpiresUtc = now + Invitation.Lifetime,
        };
        db.Invitations.Add(invitation);
        var link = urls.Absolute("/Invitations/Accept?token=" + token);

        // L10N-06: the invitee has no account yet, so the email is written in the inviter's language and time zone.
        var inviter = await db.Users.Where(u => u.Id == actorId).Select(u => new { u.Culture, u.TimeZone }).SingleAsync(cancellationToken);
        using (CultureScope.For(inviter.Culture))
        {
            email.Queue(EmailTemplates.Invitation(l, address, actor.Value.DisplayName, actor.Value.WorkspaceName, role, link, invitation.ExpiresUtc, inviter.TimeZone));
        }

        events.Raise(new MemberInvited(invitation.Id, address, role.ToString()) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Invitation {InvitationId} created for workspace {WorkspaceId} with role {Role}", invitation.Id, workspaceId, role);
        return OperationResult.Ok;
    }

    public async Task<OperationResult> RevokeInvitationAsync(Guid workspaceId, Guid actorId, Guid invitationId, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageMembers(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to manage invitations."]);
        }

        var now = Now;
        var revoked = await db.InTransactionAsync(async ct =>
        {
            var count = await db.Invitations
                .Where(i => i.Id == invitationId && i.WorkspaceId == workspaceId && i.AcceptedUtc == null && i.RevokedUtc == null)
                .Where(i => i.Role != WorkspaceRole.Owner || actor.Value.Role == WorkspaceRole.Owner)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.RevokedUtc, now), ct);
            if (count == 1)
            {
                events.Raise(new InvitationRevoked(invitationId) { WorkspaceId = workspaceId, ActorUserId = actorId });
            }

            return count;
        }, cancellationToken);
        return revoked == 1 ? OperationResult.Ok : OperationResult.Fail(l["That invitation is no longer pending."]);
    }

    /// <summary>Looks up an invitation by the token from its email, whatever its state.</summary>
    public async Task<InvitationDetails?> FindInvitationAsync(string? token, CancellationToken cancellationToken)
    {
        var hash = SecretTokens.TryHash(token);
        if (hash is null)
        {
            return null;
        }

        var row = await (from i in db.Invitations
                         join w in db.Workspaces on i.WorkspaceId equals w.Id
                         join u in db.Users on i.InvitedByUserId equals u.Id
                         where i.TokenHash == hash
                         select new { Invitation = i, WorkspaceName = w.Name, InvitedBy = u.DisplayName }).SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        var found = row.Invitation;
        var state = found.RevokedUtc is not null ? InvitationState.Revoked
            : found.AcceptedUtc is not null ? InvitationState.Accepted
            : found.ExpiresUtc <= Now ? InvitationState.Expired
            : InvitationState.Pending;
        return new InvitationDetails(found.Id, found.WorkspaceId, row.WorkspaceName, found.Email, found.NormalizedEmail, found.Role, row.InvitedBy, found.ExpiresUtc, state);
    }

    /// <summary>
    /// Accepts a pending invitation for <paramref name="user"/>, whose email must be the invited address. Returns the
    /// workspace id. Safe against double submission: only one request can mark the invitation accepted.
    /// </summary>
    public async Task<OperationResult<Guid>> AcceptInvitationAsync(Guid invitationId, NabuUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var invitation = await db.Invitations.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invitationId, cancellationToken);
        var now = Now;
        if (invitation is null || !invitation.IsPending(now))
        {
            return OperationResult<Guid>.Fail(l["This invitation is no longer valid. Ask for a new one."]);
        }

        if (!string.Equals(invitation.NormalizedEmail, user.NormalizedEmail, StringComparison.Ordinal))
        {
            return OperationResult<Guid>.Fail(l["This invitation was sent to a different email address."]);
        }

        // USR-08 (ADR 0035): an invitation sent before someone was deactivated does not let them back in.
        if (await db.WorkspaceMembers.IncludingDeactivated().AnyAsync(m => m.WorkspaceId == invitation.WorkspaceId && m.UserId == user.Id && m.DeactivatedUtc != null, cancellationToken))
        {
            return OperationResult<Guid>.Fail(l["You were deactivated in this workspace. Ask one of its admins to reactivate you."]);
        }

        // ADM-03 (ADR 0044): an invitation as a Guest, sent before the workspace stopped allowing guests.
        if (invitation.Role == WorkspaceRole.Guest && !await db.Workspaces.AnyAsync(w => w.Id == invitation.WorkspaceId && w.AllowGuests, cancellationToken))
        {
            return OperationResult<Guid>.Fail(l["This workspace no longer allows guests, so the invitation cannot be accepted."]);
        }

        var accepted = await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Invitations
                .Where(i => i.Id == invitationId && i.AcceptedUtc == null && i.RevokedUtc == null && i.ExpiresUtc > now)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.AcceptedUtc, now).SetProperty(i => i.AcceptedByUserId, user.Id), ct);
            if (updated != 1)
            {
                return false;
            }

            var joined = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO WorkspaceMembers (WorkspaceId, UserId, Role, JoinedUtc)
                SELECT {invitation.WorkspaceId}, {user.Id}, {(int)invitation.Role}, {now}
                WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers WITH (UPDLOCK, HOLDLOCK) WHERE WorkspaceId = {invitation.WorkspaceId} AND UserId = {user.Id})
                """,
                ct);
            if (joined == 1)
            {
                events.Raise(new MemberJoined(user.Id, invitation.Role.ToString(), MemberJoined.ViaInvitation) { WorkspaceId = invitation.WorkspaceId, ActorUserId = user.Id });
            }

            return true;
        }, cancellationToken);

        if (!accepted)
        {
            return OperationResult<Guid>.Fail(l["This invitation is no longer valid. Ask for a new one."]);
        }

        logger.LogInformation("Invitation {InvitationId} accepted by user {UserId}", invitationId, user.Id);
        return OperationResult<Guid>.Ok(invitation.WorkspaceId);
    }

    /// <summary>
    /// Adds a user to a workspace directly (Microsoft auto-provisioning, SEC-16; another provider's, SEC-04, with its
    /// scheme as <paramref name="via"/>). No-op if already a member.
    /// </summary>
    public async Task AddMemberAsync(Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken, string via = MemberJoined.ViaMicrosoft)
    {
        var now = Now;
        await db.InTransactionAsync(async ct =>
        {
            var joined = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO WorkspaceMembers (WorkspaceId, UserId, Role, JoinedUtc)
                SELECT {workspaceId}, {userId}, {(int)role}, {now}
                WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers WITH (UPDLOCK, HOLDLOCK) WHERE WorkspaceId = {workspaceId} AND UserId = {userId})
                """,
                ct);
            if (joined == 1)
            {
                events.Raise(new MemberJoined(userId, role.ToString(), via) { WorkspaceId = workspaceId, ActorUserId = userId });
            }

            return joined;
        }, cancellationToken);
    }

    public Task<OperationResult> ChangeRoleAsync(Guid workspaceId, Guid actorId, Guid targetUserId, WorkspaceRole role, CancellationToken cancellationToken) =>
        ChangeMemberAsync(workspaceId, actorId, targetUserId, role, cancellationToken);

    public Task<OperationResult> RemoveMemberAsync(Guid workspaceId, Guid actorId, Guid targetUserId, CancellationToken cancellationToken) =>
        ChangeMemberAsync(workspaceId, actorId, targetUserId, newRole: null, cancellationToken);

    /// <summary>ADM-02: name and default link access. GEN-05: whether new guides zoom to what was clicked.</summary>
    public async Task<OperationResult> UpdateSettingsAsync(Guid workspaceId, Guid actorId, string name, LinkAccess defaultLinkAccess, bool autoZoom, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to change workspace settings."]);
        }

        var clean = CleanName(name);
        if (clean.Length == 0)
        {
            return OperationResult.Fail(l["Enter a workspace name."]);
        }

        if (!Enum.IsDefined(defaultLinkAccess))
        {
            return OperationResult.Fail(l["Choose a default link access."]);
        }

        var current = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => new { w.Name, w.DefaultLinkAccess, w.AutoZoom, w.AllowPublicLinks }).SingleAsync(cancellationToken);
        if (defaultLinkAccess == LinkAccess.Anyone && !current.AllowPublicLinks)
        {
            // ADM-03 (ADR 0044).
            return OperationResult.Fail(l["This workspace does not allow links for anyone, so they cannot be the default."]);
        }

        var changes = new Dictionary<string, string>();
        if (!string.Equals(current.Name, clean, StringComparison.Ordinal))
        {
            changes["name"] = clean;
        }

        if (current.DefaultLinkAccess != defaultLinkAccess)
        {
            changes["defaultLinkAccess"] = defaultLinkAccess.ToString();
        }

        if (current.AutoZoom != autoZoom)
        {
            changes["autoZoom"] = autoZoom ? "on" : "off";
        }

        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.Name, clean).SetProperty(w => w.DefaultLinkAccess, defaultLinkAccess).SetProperty(w => w.AutoZoom, autoZoom), ct);
            if (changes.Count > 0)
            {
                events.Raise(new WorkspaceSettingsChanged(changes) { WorkspaceId = workspaceId, ActorUserId = actorId });
            }

            return updated;
        }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>ADM-03 (ADR 0044): the workspace's Guests (active ones), whether guests are allowed now or not.</summary>
    public Task<int> CountGuestsAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.WorkspaceMembers.IgnoreQueryFilters([QueryFilters.GuestsAllowed]).CountAsync(m => m.WorkspaceId == workspaceId && m.Role == WorkspaceRole.Guest, cancellationToken);

    /// <summary>
    /// ADM-03 (ADR 0044): the workspace's sharing policies. Turning links for anyone off makes the existing ones work for
    /// members only (and the default link access becomes members if it was anyone); turning guests off takes their
    /// access away. Nothing is deleted, so turning either back on restores what there was. ADM-03 and SHR-05 (ADR 0075):
    /// the rules for links, a password on links anyone can open and the most days a link works, apply to links made or
    /// changed from then on. Audited.
    /// </summary>
    public async Task<OperationResult> SetSharingPolicyAsync(Guid workspaceId, Guid actorId, SharingPolicy policy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var (allowPublicLinks, allowGuests, requirePassword, maxLinkExpiryDays) = policy;
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to change this workspace's settings."]);
        }

        if (!LinkPolicy.IsValidMaxExpiryDays(maxLinkExpiryDays))
        {
            return OperationResult.Fail(l["Choose how many days links can work: 1 to {0}, or leave it empty for no limit.", LinkPolicy.MaxDays]);
        }

        var current = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId)
            .Select(w => new { w.AllowPublicLinks, w.AllowGuests, w.DefaultLinkAccess, w.RequirePublicLinkPassword, w.MaxLinkExpiryDays }).SingleAsync(cancellationToken);
        var changes = new Dictionary<string, string>();
        if (requirePassword != current.RequirePublicLinkPassword)
        {
            changes["publicLinkPassword"] = requirePassword ? "required" : "not required";
        }

        if (maxLinkExpiryDays != current.MaxLinkExpiryDays)
        {
            changes["maxLinkExpiryDays"] = maxLinkExpiryDays is { } days ? days.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none";
        }

        if (current.AllowPublicLinks != allowPublicLinks)
        {
            changes["publicLinks"] = allowPublicLinks ? "allowed" : "not allowed";
        }

        if (current.AllowGuests != allowGuests)
        {
            changes["guests"] = allowGuests ? "allowed" : "not allowed";
        }

        var defaultLinkAccess = !allowPublicLinks && current.DefaultLinkAccess == LinkAccess.Anyone ? LinkAccess.Workspace : current.DefaultLinkAccess;
        if (defaultLinkAccess != current.DefaultLinkAccess)
        {
            changes["defaultLinkAccess"] = defaultLinkAccess.ToString();
        }

        if (changes.Count == 0)
        {
            return OperationResult.Ok;
        }

        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(
                s => s.SetProperty(w => w.AllowPublicLinks, allowPublicLinks)
                    .SetProperty(w => w.AllowGuests, allowGuests)
                    .SetProperty(w => w.DefaultLinkAccess, defaultLinkAccess)
                    .SetProperty(w => w.RequirePublicLinkPassword, requirePassword)
                    .SetProperty(w => w.MaxLinkExpiryDays, maxLinkExpiryDays),
                ct);
            events.Raise(new WorkspaceSettingsChanged(changes) { WorkspaceId = workspaceId, ActorUserId = actorId });
            return updated;
        }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>
    /// SEC-03 (ADR 0036): whether members who sign in with a password must set up two-factor sign-in before they enter
    /// the workspace. Someone who would be shut out by it (they sign in with a password and have not set it up) cannot
    /// turn it on.
    /// </summary>
    /// <summary>
    /// SHR-06 (ADR 0060): the sites that may show the workspace's guides in a frame (<see cref="EmbedSites"/>); empty
    /// for none. Audited with the new list.
    /// </summary>
    public async Task<OperationResult> SetEmbedSitesAsync(Guid workspaceId, Guid actorId, string? sites, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to change this workspace's settings."]);
        }

        if (EmbedSites.Parse(sites) is not { } parsed)
        {
            return OperationResult.Fail(l["Write each site as its address, such as https://intranet.example.com, one per line."]);
        }

        if (parsed.Count > EmbedSites.Max)
        {
            return OperationResult.Fail(l["List at most {0} sites.", EmbedSites.Max]);
        }

        var value = parsed.Count == 0 ? null : string.Join('\n', parsed);
        var current = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.EmbedOrigins).SingleAsync(cancellationToken);
        if (string.Equals(current, value, StringComparison.Ordinal))
        {
            return OperationResult.Ok;
        }

        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.EmbedOrigins, value), ct);
            events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["embedSites"] = parsed.Count == 0 ? "none" : string.Join(' ', parsed) })
            {
                WorkspaceId = workspaceId,
                ActorUserId = actorId,
            });
            return updated;
        }, cancellationToken);
        return OperationResult.Ok;
    }

    public async Task<OperationResult> SetRequireTwoFactorAsync(Guid workspaceId, Guid actorId, bool require, bool passwordSignIn, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to change workspace settings."]);
        }

        if (require && passwordSignIn && await SignsInWithPasswordOnlyAsync(actorId, cancellationToken))
        {
            return OperationResult.Fail(l["Set up two-factor sign-in for your own account first (Profile, Two-factor sign-in), or you would be asked to before you could open this workspace again."]);
        }

        var current = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.RequireTwoFactor).SingleAsync(cancellationToken);
        if (current == require)
        {
            return OperationResult.Ok;
        }

        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.RequireTwoFactor, require), ct);
            events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["requireTwoFactor"] = require ? "on" : "off" }) { WorkspaceId = workspaceId, ActorUserId = actorId });
            return updated;
        }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>SEC-03: the account has a password and has not set up two-factor sign-in.</summary>
    public Task<bool> SignsInWithPasswordOnlyAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users.AnyAsync(u => u.Id == userId && u.PasswordHash != null && !u.TwoFactorEnabled, cancellationToken);

    /// <summary>SEC-03: active members who have a password and have not set up two-factor sign-in.</summary>
    public Task<int> CountMembersWithoutTwoFactorAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        (from m in db.WorkspaceMembers
         join u in db.Users on m.UserId equals u.Id
         where m.WorkspaceId == workspaceId && u.PasswordHash != null && !u.TwoFactorEnabled
         select m.UserId).CountAsync(cancellationToken);

    /// <summary>
    /// LIB-08 (ADR 0031): how many days deleted items stay in the workspace's trash; null goes back to the server's
    /// default. Shortening it removes items already in the trash longer than that at the next purge (within the hour).
    /// </summary>
    public async Task<OperationResult> SetTrashRetentionAsync(Guid workspaceId, Guid actorId, int? days, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to change workspace settings."]);
        }

        if (days is < Workspace.MinTrashRetentionDays or > Workspace.MaxTrashRetentionDays)
        {
            return OperationResult.Fail(l["Enter a number of days from {0} to {1}, or leave it empty for the server's default.", Workspace.MinTrashRetentionDays, Workspace.MaxTrashRetentionDays]);
        }

        var current = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.TrashRetentionDays).SingleAsync(cancellationToken);
        if (current == days)
        {
            return OperationResult.Ok;
        }

        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.TrashRetentionDays, days), ct);
            var value = days?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "default";
            events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["trashRetentionDays"] = value }) { WorkspaceId = workspaceId, ActorUserId = actorId });
            return updated;
        }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>
    /// BRD-02 (ADR 0061): the colour and footer text of the workspace's exports; empty values go back to none (Nabu's
    /// blue, no footer). Audited with what changed.
    /// </summary>
    public async Task<OperationResult> SetBrandingAsync(Guid workspaceId, Guid actorId, string? colour, string? footer, CancellationToken cancellationToken) =>
        await SetBrandingAsync(workspaceId, actorId, colour, footer, showNabuCredit: null, cancellationToken);

    /// <summary>
    /// BRD-01, BRD-02 and BRD-04 (ADR 0061, ADR 0066): the workspace's colour (in the app, its viewer and its exports),
    /// the footer text of its exports, and whether shared guides say "Made with Nabu" (left as it is when null).
    /// </summary>
    public async Task<OperationResult> SetBrandingAsync(Guid workspaceId, Guid actorId, string? colour, string? footer, bool? showNabuCredit, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to change workspace settings."]);
        }

        var brandColour = Branding.NormaliseColour(colour, out var validColour);
        if (!validColour)
        {
            return OperationResult.Fail(l["Write the colour as # and six hexadecimal digits, such as #1a73e8."]);
        }

        var footerText = Branding.NormaliseFooter(footer);
        if (footerText?.Length > Branding.FooterMaxLength)
        {
            return OperationResult.Fail(l["Keep the footer text to {0} characters.", Branding.FooterMaxLength]);
        }

        var current = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId)
            .Select(w => new { w.BrandColour, w.ExportFooter, w.ShowNabuCredit }).SingleAsync(cancellationToken);
        var credit = showNabuCredit ?? current.ShowNabuCredit;
        var changes = new Dictionary<string, string>();
        if (!string.Equals(current.BrandColour, brandColour, StringComparison.Ordinal))
        {
            changes["brandColour"] = brandColour ?? "default";
        }

        if (!string.Equals(current.ExportFooter, footerText, StringComparison.Ordinal))
        {
            changes["exportFooter"] = footerText is null ? "removed" : "changed";
        }

        if (credit != current.ShowNabuCredit)
        {
            changes["showNabuCredit"] = credit ? "true" : "false";
        }

        if (changes.Count == 0)
        {
            return OperationResult.Ok;
        }

        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(
                s => s.SetProperty(w => w.BrandColour, brandColour).SetProperty(w => w.ExportFooter, footerText).SetProperty(w => w.ShowNabuCredit, credit), ct);
            events.Raise(new WorkspaceSettingsChanged(changes) { WorkspaceId = workspaceId, ActorUserId = actorId });
            return updated;
        }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>
    /// ANL-06 (ADR 0063): what is recorded about who reads the workspace's guides. Readings already recorded follow at
    /// once: anonymous takes the names off them, off deletes them; the daily counts stay. Audited with the new mode.
    /// </summary>
    public async Task<OperationResult> SetAnalyticsModeAsync(Guid workspaceId, Guid actorId, Nabu.Core.Analytics.AnalyticsMode mode, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to change workspace settings."]);
        }

        if (!Enum.IsDefined(mode))
        {
            return OperationResult.Fail(l["Choose what analytics record."]);
        }

        if (!Nabu.Core.Analytics.AnalyticsModes.IsAllowed(mode, analyticsOptions.Value.Limit))
        {
            return OperationResult.Fail(l["This server does not allow that much to be recorded about readers."]);
        }

        var current = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.AnalyticsMode).SingleAsync(cancellationToken);
        if (current == mode)
        {
            return OperationResult.Ok;
        }

        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.AnalyticsMode, mode), ct);
            if (mode == Nabu.Core.Analytics.AnalyticsMode.Anonymous)
            {
                await db.GuideViews.Where(v => v.WorkspaceId == workspaceId && v.UserId != null).ExecuteUpdateAsync(s => s.SetProperty(v => v.UserId, (Guid?)null), ct);
                await db.PageViews.Where(v => v.WorkspaceId == workspaceId && v.UserId != null).ExecuteUpdateAsync(s => s.SetProperty(v => v.UserId, (Guid?)null), ct);
            }
            else if (mode == Nabu.Core.Analytics.AnalyticsMode.Off)
            {
                await db.GuideViews.Where(v => v.WorkspaceId == workspaceId).ExecuteDeleteAsync(ct);
                await db.PageViews.Where(v => v.WorkspaceId == workspaceId).ExecuteDeleteAsync(ct);
            }

            // ADR 0080: readings already counted leave nothing in the outbox; those not yet counted are counted under
            // the new mode when they are delivered (without names, or not at all).
            if (mode != Nabu.Core.Analytics.AnalyticsMode.Named)
            {
                await db.OutboxMessages.Where(m => m.WorkspaceId == workspaceId && m.Type == ItemViewed.Name && m.DispatchedUtc != null).ExecuteDeleteAsync(ct);
            }

            events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["analytics"] = mode.ToString().ToLowerInvariant() })
            {
                WorkspaceId = workspaceId,
                ActorUserId = actorId,
            });
            return updated;
        }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>ADM-02: replaces the logo blob key and returns the previous one so the caller can delete it.</summary>
    public async Task<OperationResult<string?>> SetLogoAsync(Guid workspaceId, Guid actorId, string? logoBlobKey, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageSettings(actor.Value.Role))
        {
            return OperationResult<string?>.Fail(l["You don't have permission to change workspace settings."]);
        }

        var previous = await db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.LogoBlobKey).SingleOrDefaultAsync(cancellationToken);
        await db.InTransactionAsync(async ct =>
        {
            var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.LogoBlobKey, logoBlobKey), ct);
            events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["logo"] = logoBlobKey is null ? "removed" : "changed" }) { WorkspaceId = workspaceId, ActorUserId = actorId });
            return updated;
        }, cancellationToken);
        return OperationResult<string?>.Ok(previous);
    }

    /// <summary>SEC-16: ids of the pending invitations sent to an address, newest first.</summary>
    public async Task<IReadOnlyList<Guid>> FindPendingInvitationIdsAsync(string emailAddress, CancellationToken cancellationToken)
    {
        var normalized = normalizer.NormalizeEmail((emailAddress ?? string.Empty).Trim());
        var now = Now;
        return await db.Invitations
            .Where(i => i.NormalizedEmail == normalized && i.AcceptedUtc == null && i.RevokedUtc == null && i.ExpiresUtc > now)
            .OrderByDescending(i => i.CreatedUtc)
            .Select(i => i.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>SEC-16: the workspace that people from this Microsoft tenant join automatically, if any.</summary>
    /// <summary>
    /// SEC-04: the workspace people who sign in with an OpenID Connect provider join automatically: the one whose
    /// address name is <paramref name="slug"/>, or, when it is empty, the server's only workspace. Null when there is
    /// no such workspace, or several and none is named.
    /// </summary>
    public async Task<Guid?> FindWorkspaceForProviderAsync(string? slug, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(slug))
        {
            var name = slug.Trim().ToLowerInvariant();
            return await db.Workspaces.Where(w => w.Slug == name).Select(w => (Guid?)w.Id).SingleOrDefaultAsync(cancellationToken);
        }

        var first = await db.Workspaces.OrderBy(w => w.Id).Select(w => w.Id).Take(2).ToListAsync(cancellationToken);
        return first.Count == 1 ? first[0] : null;
    }

    public async Task<Guid?> FindWorkspaceForTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var normalized = EntraTenants.Normalize(tenantId);
        return normalized is null
            ? null
            : await db.Workspaces.Where(w => w.EntraTenantId == normalized).Select(w => (Guid?)w.Id).SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// SEC-16: lets people from a Microsoft work or school tenant join this workspace automatically (or, with null,
    /// stops it). Owners only; a tenant can be bound to one workspace at most.
    /// </summary>
    public async Task<OperationResult> SetEntraTenantAsync(Guid workspaceId, Guid actorId, string? tenantId, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || actor.Value.Role != WorkspaceRole.Owner)
        {
            return OperationResult.Fail(l["Only an owner can change who joins automatically."]);
        }

        string? normalized = null;
        if (tenantId is not null)
        {
            if (!EntraTenants.IsOrganisation(tenantId))
            {
                return OperationResult.Fail(l["Only a work or school Microsoft organisation can join automatically, not personal Microsoft accounts."]);
            }

            normalized = EntraTenants.Normalize(tenantId)!;
            if (await db.Workspaces.AnyAsync(w => w.EntraTenantId == normalized && w.Id != workspaceId, cancellationToken))
            {
                return OperationResult.Fail(l["Another workspace on this server already lets people from this Microsoft organisation join."]);
            }
        }

        try
        {
            await db.InTransactionAsync(async ct =>
            {
                var updated = await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.EntraTenantId, normalized), ct);
                events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["microsoftTenant"] = normalized ?? "none" }) { WorkspaceId = workspaceId, ActorUserId = actorId });
                return updated;
            }, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            db.ChangeTracker.Clear();
            return OperationResult.Fail(l["Another workspace on this server already lets people from this Microsoft organisation join."]);
        }

        logger.LogInformation("Workspace {WorkspaceId} Microsoft tenant set to {TenantId} by {UserId}", workspaceId, normalized ?? "(none)", actorId);
        return OperationResult.Ok;
    }


    public static string CleanName(string? name)
    {
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length > Workspace.NameMaxLength ? clean[..Workspace.NameMaxLength] : clean;
    }

    private async Task<OperationResult> ChangeMemberAsync(Guid workspaceId, Guid actorId, Guid targetUserId, WorkspaceRole? newRole, CancellationToken cancellationToken)
    {
        if (actorId == targetUserId)
        {
            return OperationResult.Fail(l["You can't change your own membership. Ask another owner or admin."]);
        }

        var actor = await GetActorAsync(workspaceId, actorId, cancellationToken);
        if (actor is null || !WorkspacePermissions.CanManageMembers(actor.Value.Role))
        {
            return OperationResult.Fail(l["You don't have permission to manage members."]);
        }

        if (newRole is { } granted && !WorkspacePermissions.CanGrant(actor.Value.Role, granted))
        {
            return OperationResult.Fail(l["You don't have permission to give that role."]);
        }

        return await db.InTransactionAsync(async ct =>
        {
            // Lock the owners so two concurrent demotions cannot leave the workspace without one. USR-08: a deactivated
            // owner does not count (and cannot be changed: the query filter leaves them out of the lookups below).
            var owners = await CountActiveOwnersAsync(db, workspaceId, ct);

            // SEC-08 (ADR 0037): an API key's service account changes only with its key, on the keys page.
            var target = await db.WorkspaceMembers.AsNoTracking()
                .SingleOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == targetUserId && !db.Users.Any(u => u.Id == m.UserId && u.IsServiceAccount), ct);
            if (target is null)
            {
                return OperationResult.Fail(l["That person is not a member of this workspace."]);
            }

            if (!WorkspacePermissions.CanManage(actor.Value.Role, target.Role))
            {
                return OperationResult.Fail(l["Only an owner can change another owner."]);
            }

            if (target.Role == WorkspaceRole.Owner && newRole != WorkspaceRole.Owner && owners <= 1)
            {
                return OperationResult.Fail(l["A workspace needs at least one owner."]);
            }

            var query = db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId && m.UserId == targetUserId);
            if (newRole is { } role)
            {
                await query.ExecuteUpdateAsync(s => s.SetProperty(m => m.Role, role), ct);
                if (role != target.Role)
                {
                    events.Raise(new MemberRoleChanged(targetUserId, target.Role.ToString(), role.ToString()) { WorkspaceId = workspaceId, ActorUserId = actorId });
                }
            }
            else
            {
                // SHR-01, USR-05, USR-06: grants and team memberships end with the membership, so someone who rejoins
                // later starts with none.
                await db.Grants
                    .Where(g => g.WorkspaceId == workspaceId && g.PrincipalType == PrincipalType.User && g.PrincipalId == targetUserId)
                    .ExecuteDeleteAsync(ct);
                await db.TeamMembers
                    .Where(m => m.UserId == targetUserId && db.Teams.Any(t => t.Id == m.TeamId && t.WorkspaceId == workspaceId))
                    .ExecuteDeleteAsync(ct);
                await query.ExecuteDeleteAsync(ct);

                // SEC-08 (ADR 0037): their access tokens limited to this workspace never work again, even if they rejoin.
                await ApiTokenService.RevokePersonalTokensAsync(db, targetUserId, workspaceId, Now, ct);
                events.Raise(new MemberRemoved(targetUserId, target.Role.ToString()) { WorkspaceId = workspaceId, ActorUserId = actorId });
            }

            logger.LogInformation(
                "Member {UserId} of workspace {WorkspaceId} {Change} by {ActorId}",
                targetUserId,
                workspaceId,
                newRole is null ? "removed" : $"set to {newRole}",
                actorId);
            return OperationResult.Ok;
        }, cancellationToken);
    }

    /// <summary>
    /// The workspace's active owners, counted under a lock on its memberships that lasts until the caller's transaction
    /// ends, so concurrent changes to members (USR-03, USR-08) never leave it without an owner.
    /// </summary>
    internal static Task<int> CountActiveOwnersAsync(NabuDbContext db, Guid workspaceId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS [Value] FROM WorkspaceMembers WITH (UPDLOCK, HOLDLOCK) WHERE WorkspaceId = {workspaceId} AND Role = {(int)WorkspaceRole.Owner} AND DeactivatedUtc IS NULL")
            .SingleAsync(cancellationToken);

    private async Task<(WorkspaceRole Role, string DisplayName, string WorkspaceName)?> GetActorAsync(Guid workspaceId, Guid actorId, CancellationToken cancellationToken)
    {
        var row = await (from m in db.WorkspaceMembers
                         join u in db.Users on m.UserId equals u.Id
                         join w in db.Workspaces on m.WorkspaceId equals w.Id
                         where m.WorkspaceId == workspaceId && m.UserId == actorId
                         select new { m.Role, u.DisplayName, WorkspaceName = w.Name }).SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : (row.Role, row.DisplayName, row.WorkspaceName);
    }
}
