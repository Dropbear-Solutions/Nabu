using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;

namespace Nabu.Infrastructure.Permissions;

/// <summary>
/// A person or a team given access directly on an item. <see cref="MaxLevel"/> is the most they can be given (a
/// person's role caps it; <see cref="AccessLevel.None"/> for someone no longer an active member). <see cref="Members"/>
/// is how many people are in a team. <see cref="IsApiKey"/> marks a workspace API key's service account (SEC-08).
/// </summary>
public sealed record AccessEntry(PrincipalType PrincipalType, Guid PrincipalId, string Name, string? Email, WorkspaceRole? Role, AccessLevel Level, AccessLevel MaxLevel, int? Members = null, bool IsApiKey = false);

/// <summary>
/// Access that reaches an item from a folder above it. <see cref="FolderName"/> is null when the person asking cannot
/// see that folder. <see cref="IsApiKey"/> marks a workspace API key's service account (SEC-08).
/// </summary>
public sealed record InheritedAccess(Guid FolderId, string? FolderName, PrincipalType PrincipalType, Guid PrincipalId, string Name, AccessLevel Level, bool IsApiKey = false);

/// <summary>Someone, or a team, who could be given access to an item. <see cref="IsApiKey"/> marks a workspace API key (SEC-08).</summary>
public sealed record AccessCandidate(PrincipalType PrincipalType, Guid PrincipalId, string Name, string? Email, WorkspaceRole? Role, AccessLevel MaxLevel, int? Members = null, bool IsApiKey = false);

/// <summary>Who has access to an item: its owner (a guide's), access given on it, and access from folders above it.</summary>
public sealed record AccessList(Guid? OwnerId, string? OwnerName, IReadOnlyList<AccessEntry> Entries, IReadOnlyList<InheritedAccess> Inherited);

/// <summary>
/// The outcome of an access command. <see cref="Forbidden"/> marks a refusal to someone who can see the item but not
/// manage it (403); other refusals are about the request (400).
/// </summary>
public sealed record AccessResult(LibraryOutcome Outcome, string? Error = null, AccessEntry? Entry = null, AccessList? List = null, bool Forbidden = false)
{
    public static AccessResult NotFound { get; } = new(LibraryOutcome.NotFound);

    public static AccessResult Refused(string error) => new(LibraryOutcome.Refused, error);
}

/// <summary>
/// USR-05 and USR-06 (ADR 0025): who has access to a folder or a guide, at View, Comment, Edit or Manage. Only people
/// who manage the item see or change it. A person's level is capped by their role (Viewers and Guests at most
/// Comment); a team's is capped for each of its members when access is worked out. Owners and admins already manage
/// everything, so they are not offered. Access given on a folder reaches everything below it, down to the next
/// Restricted folder; personal spaces are not shared this way. SEC-08 (ADR 0037): a workspace API key's service
/// account can be given access like a person (so a key can read a Restricted folder), and is marked as an API key.
/// </summary>
public sealed class GrantService(
    NabuDbContext db,
    IPermissionService permissions,
    IDomainEvents events,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<GrantService> logger)
{
    public const int MaxCandidates = 10;
    public const int MaxQueryLength = 100;

    public async Task<AccessResult> ListAsync(Guid userId, ItemRef item, CancellationToken cancellationToken)
    {
        var (target, refused) = await CheckAsync(userId, item, cancellationToken);
        if (refused is not null)
        {
            return refused;
        }

        var people = await (from g in Grants(item).Where(g => g.PrincipalType == PrincipalType.User)
                            join u in db.Users.AsNoTracking() on g.PrincipalId equals u.Id
                            join m in db.WorkspaceMembers.AsNoTracking() on new { g.WorkspaceId, UserId = u.Id } equals new { m.WorkspaceId, m.UserId } into members
                            from m in members.DefaultIfEmpty()
                            select new { g.PrincipalId, u.DisplayName, u.Email, Role = m == null || m.DeactivatedUtc != null ? (WorkspaceRole?)null : m.Role, g.Level, u.IsServiceAccount })
            .ToListAsync(cancellationToken);
        var teams = await (from g in Grants(item).Where(g => g.PrincipalType == PrincipalType.Team)
                           join t in db.Teams.AsNoTracking() on g.PrincipalId equals t.Id
                           select new { g.PrincipalId, t.Name, g.Level, Members = db.TeamMembers.Count(tm => tm.TeamId == t.Id) })
            .ToListAsync(cancellationToken);
        List<AccessEntry> entries =
        [
            .. teams.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(t => new AccessEntry(PrincipalType.Team, t.PrincipalId, t.Name, null, null, t.Level, AccessLevel.Manage, t.Members)),
            .. people.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new AccessEntry(PrincipalType.User, p.PrincipalId, p.DisplayName, p.Email, p.Role, p.Level, p.Role is { } r ? PermissionRules.Cap(r) : AccessLevel.None, IsApiKey: p.IsServiceAccount)),
        ];
        var inherited = await InheritedAsync(userId, target!, cancellationToken);
        return new AccessResult(LibraryOutcome.Done, List: new AccessList(target!.OwnerId, target.OwnerName, entries, inherited));
    }

    /// <summary>Gives a person or a team <paramref name="level"/> on an item, or changes the level they have.</summary>
    public async Task<AccessResult> SetAsync(Guid actorId, ItemRef item, PrincipalType principalType, Guid principalId, AccessLevel level, CancellationToken cancellationToken)
    {
        var (target, refused) = await CheckAsync(actorId, item, cancellationToken);
        if (refused is not null)
        {
            return refused;
        }

        if (level is < AccessLevel.View or > AccessLevel.Manage || !Enum.IsDefined(principalType))
        {
            return AccessResult.Refused(l["Choose View, Comment, Edit or Manage."]);
        }

        AccessEntry entry;
        if (principalType == PrincipalType.Team)
        {
            var team = await db.Teams.AsNoTracking()
                .Where(t => t.Id == principalId && t.WorkspaceId == target!.WorkspaceId)
                .Select(t => new { t.Name, Members = db.TeamMembers.Count(m => m.TeamId == t.Id) })
                .SingleOrDefaultAsync(cancellationToken);
            if (team is null)
            {
                return AccessResult.Refused(l["That team is not in this workspace."]);
            }

            entry = new AccessEntry(PrincipalType.Team, principalId, team.Name, null, null, level, AccessLevel.Manage, team.Members);
        }
        else
        {
            var person = await (from m in db.WorkspaceMembers.AsNoTracking()
                                join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                                where m.WorkspaceId == target!.WorkspaceId && m.UserId == principalId && m.DeactivatedUtc == null
                                select new { u.DisplayName, u.Email, m.Role, u.IsServiceAccount })
                .SingleOrDefaultAsync(cancellationToken);
            if (person is null)
            {
                return AccessResult.Refused(l["That person is not a member of this workspace."]);
            }

            if (person.Role >= WorkspaceRole.Admin)
            {
                return AccessResult.Refused(person.Role == WorkspaceRole.Owner
                    ? l["{0} is a workspace owner and can already manage everything.", person.DisplayName]
                    : l["{0} is a workspace admin and can already manage everything.", person.DisplayName]);
            }

            if (target!.OwnerId == principalId)
            {
                return AccessResult.Refused(item.Type == ItemType.Page ? l["{0} owns this page.", person.DisplayName] : l["{0} owns this guide.", person.DisplayName]);
            }

            var max = PermissionRules.Cap(person.Role);
            if (level > max)
            {
                return AccessResult.Refused(person.Role == WorkspaceRole.Guest
                    ? l["{0} is a Guest in this workspace, so the most they can be given is “Can comment”.", person.DisplayName]
                    : l["{0} is a Viewer in this workspace, so the most they can be given is “Can comment”.", person.DisplayName]);
            }

            entry = new AccessEntry(PrincipalType.User, principalId, person.DisplayName, person.Email, person.Role, level, max, IsApiKey: person.IsServiceAccount);
        }

        var previous = await Grants(item)
            .Where(g => g.PrincipalType == principalType && g.PrincipalId == principalId)
            .Select(g => (AccessLevel?)g.Level)
            .SingleOrDefaultAsync(cancellationToken);
        await db.InTransactionAsync(
            ct => WriteAsync(actorId, target!.WorkspaceId, item, target.Name, principalType, principalId, level, previous, ct),
            cancellationToken);
        permissions.Forget();
        logger.LogInformation("{ItemType} {ItemId}: {PrincipalType} {PrincipalId} given {Level} by {ActorId}", item.Type, item.Id, principalType, principalId, level, actorId);
        return new AccessResult(LibraryOutcome.Done, Entry: entry);
    }

    /// <summary>
    /// COL-05 (ADR 0041, for pages ADR 0074): when a guide or a page changes owner, its previous owner keeps <paramref name="level"/> on it (no more
    /// than their role allows) through a grant, unless they manage everything already (owners and admins) or are no
    /// longer an active member. A grant they have that is as high already stays as it is. Runs in the caller's
    /// transaction, which has checked that the guide may be transferred, and raises <c>access.granted</c> as any grant
    /// does. Returns the level they now hold through a grant on the guide, if any.
    /// </summary>
    internal async Task<AccessLevel?> KeepPreviousOwnerAsync(Guid actorId, Guid workspaceId, ItemRef item, string title, Guid previousOwnerId, AccessLevel level, CancellationToken cancellationToken)
    {
        var role = await db.WorkspaceMembers.AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId && m.UserId == previousOwnerId)
            .Select(m => (WorkspaceRole?)m.Role)
            .SingleOrDefaultAsync(cancellationToken);
        if (role is not { } held || held >= WorkspaceRole.Admin)
        {
            return null;
        }

        var capped = (AccessLevel)Math.Min((int)level, (int)PermissionRules.Cap(held));
        var previous = await Grants(item)
            .Where(g => g.PrincipalType == PrincipalType.User && g.PrincipalId == previousOwnerId)
            .Select(g => (AccessLevel?)g.Level)
            .SingleOrDefaultAsync(cancellationToken);
        if (previous >= capped)
        {
            return previous;
        }

        await WriteAsync(actorId, workspaceId, item, title, PrincipalType.User, previousOwnerId, capped, previous, cancellationToken);
        return capped;
    }

    /// <summary>
    /// COL-05: the new owner of a guide needs no grant on it (an owner manages their guide, and <see cref="SetAsync"/>
    /// gives none to an owner), so one they had is taken away, with <c>access.removed</c>. Runs in the caller's
    /// transaction.
    /// </summary>
    internal async Task DropOwnerGrantAsync(Guid actorId, Guid workspaceId, ItemRef item, string title, Guid ownerId, CancellationToken cancellationToken)
    {
        if (await db.Grants.Where(g => g.ItemType == item.Type && g.ItemId == item.Id && g.PrincipalType == PrincipalType.User && g.PrincipalId == ownerId)
            .ExecuteDeleteAsync(cancellationToken) > 0)
        {
            events.Raise(new AccessRemoved(item.Type.ToString(), item.Id, title, nameof(PrincipalType.User), ownerId) { WorkspaceId = workspaceId, ActorUserId = actorId });
        }
    }

    /// <summary>
    /// Gives a person or a team <paramref name="level"/> on the item, or changes their level, in the caller's
    /// transaction, and raises <c>access.granted</c> when the level changed.
    /// </summary>
    private async Task<int> WriteAsync(Guid actorId, Guid workspaceId, ItemRef item, string itemName, PrincipalType principalType, Guid principalId, AccessLevel level, AccessLevel? previous, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;

        // One atomic statement, so two people giving access at once cannot collide on the key.
        var written = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            MERGE [Grants] WITH (HOLDLOCK) AS t
            USING (SELECT {(int)item.Type} AS [ItemType], {item.Id} AS [ItemId], {(int)principalType} AS [PrincipalType], {principalId} AS [PrincipalId]) AS s
            ON t.[ItemType] = s.[ItemType] AND t.[ItemId] = s.[ItemId] AND t.[PrincipalType] = s.[PrincipalType] AND t.[PrincipalId] = s.[PrincipalId]
            WHEN MATCHED THEN UPDATE SET [Level] = {(int)level}
            WHEN NOT MATCHED THEN INSERT ([Id], [WorkspaceId], [ItemType], [ItemId], [PrincipalType], [PrincipalId], [Level], [CreatedByUserId], [CreatedUtc])
                VALUES ({Guid.CreateVersion7()}, {workspaceId}, {(int)item.Type}, {item.Id}, {(int)principalType}, {principalId}, {(int)level}, {actorId}, {now});
            """,
            cancellationToken);
        if (previous != level)
        {
            events.Raise(new AccessGranted(item.Type.ToString(), item.Id, itemName, principalType.ToString(), principalId, level.ToString(), previous?.ToString())
            {
                WorkspaceId = workspaceId,
                ActorUserId = actorId,
            });
        }

        return written;
    }

    /// <summary>
    /// Takes away the access given to a person or a team on the item; access reaching them from elsewhere stays.
    /// Taking away access that was not given is not an error.
    /// </summary>
    public async Task<AccessResult> RemoveAsync(Guid actorId, ItemRef item, PrincipalType principalType, Guid principalId, CancellationToken cancellationToken)
    {
        var (target, refused) = await CheckAsync(actorId, item, cancellationToken);
        if (refused is not null)
        {
            return refused;
        }

        var removed = await db.InTransactionAsync(async ct =>
        {
            var count = await db.Grants.Where(g => g.ItemType == item.Type && g.ItemId == item.Id && g.PrincipalType == principalType && g.PrincipalId == principalId).ExecuteDeleteAsync(ct);
            if (count > 0)
            {
                events.Raise(new AccessRemoved(item.Type.ToString(), item.Id, target!.Name, principalType.ToString(), principalId) { WorkspaceId = target.WorkspaceId, ActorUserId = actorId });
            }

            return count;
        }, cancellationToken);
        if (removed > 0)
        {
            permissions.Forget();
            logger.LogInformation("{ItemType} {ItemId}: access of {PrincipalType} {PrincipalId} removed by {ActorId}", item.Type, item.Id, principalType, principalId, actorId);
        }

        return new AccessResult(LibraryOutcome.Done);
    }

    /// <summary>
    /// Teams, then people, of the item's workspace whose name (or email) contains <paramref name="query"/> and who could
    /// be given access to it: not already given access on it, not owners or admins, not the guide's owner and not the
    /// person asking. Guests are included, and so are API keys (SEC-08), marked as such. At most
    /// <see cref="MaxCandidates"/> of each.
    /// </summary>
    public async Task<(AccessResult Result, IReadOnlyList<AccessCandidate> Candidates)> CandidatesAsync(Guid userId, ItemRef item, string? query, CancellationToken cancellationToken)
    {
        var (target, refused) = await CheckAsync(userId, item, cancellationToken);
        if (refused is not null)
        {
            return (refused, []);
        }

        var text = (query ?? string.Empty).Trim();
        if (text.Length > MaxQueryLength)
        {
            text = text[..MaxQueryLength];
        }

        var given = Grants(item);
        var people = from m in db.WorkspaceMembers.AsNoTracking()
                     join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                     where m.WorkspaceId == target!.WorkspaceId
                         && m.DeactivatedUtc == null
                         && m.Role < WorkspaceRole.Admin
                         && m.UserId != userId
                         && m.UserId != target.OwnerId
                         && !given.Any(g => g.PrincipalType == PrincipalType.User && g.PrincipalId == m.UserId)
                     select new { u.Id, u.DisplayName, u.Email, m.Role, u.IsServiceAccount };
        var teams = db.Teams.AsNoTracking()
            .Where(t => t.WorkspaceId == target!.WorkspaceId && !given.Any(g => g.PrincipalType == PrincipalType.Team && g.PrincipalId == t.Id));
        if (text.Length > 0)
        {
            // EF Core escapes LIKE wildcards in the parameter, so the text is matched literally.
            people = people.Where(p => p.DisplayName.Contains(text) || (p.Email != null && p.Email.Contains(text)));
            teams = teams.Where(t => t.Name.Contains(text));
        }

        var foundTeams = await teams.OrderBy(t => t.Name).Take(MaxCandidates)
            .Select(t => new { t.Id, t.Name, Members = db.TeamMembers.Count(m => m.TeamId == t.Id) })
            .ToListAsync(cancellationToken);
        var foundPeople = await people.OrderBy(p => p.DisplayName).ThenBy(p => p.Email).Take(MaxCandidates).ToListAsync(cancellationToken);
        return (new AccessResult(LibraryOutcome.Done),
        [
            .. foundTeams.Select(t => new AccessCandidate(PrincipalType.Team, t.Id, t.Name, null, null, AccessLevel.Manage, t.Members)),
            .. foundPeople.Select(p => new AccessCandidate(PrincipalType.User, p.Id, p.DisplayName, p.Email, p.Role, PermissionRules.Cap(p.Role), IsApiKey: p.IsServiceAccount)),
        ]);
    }

    /// <summary>
    /// LIB-09: teams, then people, of the workspace whose name (or email) contains <paramref name="query"/>, for giving or
    /// taking away access on many items at once. Each item is checked when the bulk action reaches it, so this is not
    /// about one item: everyone who could be given access somewhere is offered (not owners or admins, not the person
    /// asking; Guests and API keys included, marked). Only Editors and above change access (a Viewer manages nothing),
    /// so others get nobody. At most <see cref="MaxCandidates"/> of each.
    /// </summary>
    public async Task<IReadOnlyList<AccessCandidate>> WorkspaceCandidatesAsync(Guid workspaceId, Guid userId, WorkspaceRole role, string? query, CancellationToken cancellationToken)
    {
        if (role < WorkspaceRole.Editor)
        {
            return [];
        }

        var text = (query ?? string.Empty).Trim();
        if (text.Length > MaxQueryLength)
        {
            text = text[..MaxQueryLength];
        }

        var people = from m in db.WorkspaceMembers.AsNoTracking()
                     join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                     where m.WorkspaceId == workspaceId && m.DeactivatedUtc == null && m.Role < WorkspaceRole.Admin && m.UserId != userId
                     select new { u.Id, u.DisplayName, u.Email, m.Role, u.IsServiceAccount };
        var teams = db.Teams.AsNoTracking().Where(t => t.WorkspaceId == workspaceId);
        if (text.Length > 0)
        {
            // EF Core escapes LIKE wildcards in the parameter, so the text is matched literally.
            people = people.Where(p => p.DisplayName.Contains(text) || (p.Email != null && p.Email.Contains(text)));
            teams = teams.Where(t => t.Name.Contains(text));
        }

        var foundTeams = await teams.OrderBy(t => t.Name).Take(MaxCandidates)
            .Select(t => new { t.Id, t.Name, Members = db.TeamMembers.Count(m => m.TeamId == t.Id) })
            .ToListAsync(cancellationToken);
        var foundPeople = await people.OrderBy(p => p.DisplayName).ThenBy(p => p.Email).Take(MaxCandidates).ToListAsync(cancellationToken);
        return
        [
            .. foundTeams.Select(t => new AccessCandidate(PrincipalType.Team, t.Id, t.Name, null, null, AccessLevel.Manage, t.Members)),
            .. foundPeople.Select(p => new AccessCandidate(PrincipalType.User, p.Id, p.DisplayName, p.Email, p.Role, PermissionRules.Cap(p.Role), IsApiKey: p.IsServiceAccount)),
        ];
    }

    /// <summary>The item, when the person manages it; otherwise "not found" (they cannot see it) or a 403 refusal.</summary>
    private async Task<(Target? Target, AccessResult? Refused)> CheckAsync(Guid userId, ItemRef item, CancellationToken cancellationToken)
    {
        if (item.Type is not (ItemType.Guide or ItemType.Page or ItemType.Folder))
        {
            return (null, AccessResult.NotFound);
        }

        var level = await permissions.GetLevelAsync(userId, item, cancellationToken);
        if (level == AccessLevel.None || await ItemAsync(item, cancellationToken) is not { } target)
        {
            return (null, AccessResult.NotFound);
        }

        return level < AccessLevel.Manage
            ? (null, new AccessResult(LibraryOutcome.Refused, l["You need Manage access to change who can open this."], Forbidden: true))
            : (target, null);
    }

    private IQueryable<Grant> Grants(ItemRef item) =>
        db.Grants.AsNoTracking().Where(g => g.ItemType == item.Type && g.ItemId == item.Id);

    private Task<Target?> ItemAsync(ItemRef item, CancellationToken cancellationToken) => item.Type switch
    {
        ItemType.Guide => (from g in db.Guides.AsNoTracking()
                           join f in db.Folders.AsNoTracking() on g.FolderId equals f.Id
                           where g.Id == item.Id && g.DeletedUtc == null
                           select new Target(g.WorkspaceId, g.Title, g.OwnerId, db.Users.Where(u => u.Id == g.OwnerId).Select(u => u.DisplayName).FirstOrDefault(), f.Path, f.BoundaryPath, true))
            .SingleOrDefaultAsync(cancellationToken),

        // USR-05 and USR-06 for pages (ADR 0074): access is given on a page as on a guide.
        ItemType.Page => (from p in db.Pages.AsNoTracking()
                          join f in db.Folders.AsNoTracking() on p.FolderId equals f.Id
                          where p.Id == item.Id && p.DeletedUtc == null
                          select new Target(p.WorkspaceId, p.Title, p.OwnerId, db.Users.Where(u => u.Id == p.OwnerId).Select(u => u.DisplayName).FirstOrDefault(), f.Path, f.BoundaryPath, true))
            .SingleOrDefaultAsync(cancellationToken),
        _ => db.Folders.AsNoTracking()
            .Where(f => f.Id == item.Id && f.DeletedUtc == null && f.Kind == FolderKind.Shared)
            .Select(f => new Target(f.WorkspaceId, f.Name, null, null, f.Path, f.BoundaryPath, false))
            .SingleOrDefaultAsync(cancellationToken),
    };

    /// <summary>
    /// Access given on the folders whose grants reach the item: for a guide or a page, its folder and those above it; for a
    /// folder, those above it; in both cases only down from the nearest Restricted folder (ADR 0025). Personal spaces
    /// are left out (only their owner is given access there).
    /// </summary>
    private async Task<IReadOnlyList<InheritedAccess>> InheritedAsync(Guid userId, Target target, CancellationToken cancellationToken)
    {
        var chain = Folder.IdsIn(target.FolderPath).ToList();
        if (!target.IsItem && chain.Count > 0)
        {
            chain.RemoveAt(chain.Count - 1);
        }

        var start = target.BoundaryPath is { } boundary ? Folder.DepthOf(boundary) - 1 : 0;
        var reaching = chain.Skip(start).ToList();
        if (reaching.Count == 0)
        {
            return [];
        }

        var folders = await db.Folders.AsNoTracking()
            .Where(f => reaching.Contains(f.Id) && f.Kind == FolderKind.Shared)
            .Select(f => new { f.Id, f.Name })
            .ToDictionaryAsync(f => f.Id, f => f.Name, cancellationToken);
        if (folders.Count == 0)
        {
            return [];
        }

        var ids = folders.Keys.ToList();
        var grants = await (from g in db.Grants.AsNoTracking()
                            where g.ItemType == ItemType.Folder && ids.Contains(g.ItemId)
                            let person = g.PrincipalType == PrincipalType.User ? db.Users.Where(u => u.Id == g.PrincipalId).Select(u => u.DisplayName).FirstOrDefault() : null
                            let team = g.PrincipalType == PrincipalType.Team ? db.Teams.Where(t => t.Id == g.PrincipalId).Select(t => t.Name).FirstOrDefault() : null
                            let apiKey = g.PrincipalType == PrincipalType.User && db.Users.Any(u => u.Id == g.PrincipalId && u.IsServiceAccount)
                            select new { g.ItemId, g.PrincipalType, g.PrincipalId, Name = person ?? team, g.Level, ApiKey = apiKey })
            .ToListAsync(cancellationToken);
        var levels = await permissions.GetFolderLevelsAsync(userId, ids, cancellationToken);
        var order = reaching.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
        return [.. grants
            .Where(g => g.Name is not null)
            .OrderBy(g => order[g.ItemId])
            .ThenBy(g => g.PrincipalType)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new InheritedAccess(
                g.ItemId,
                levels.GetValueOrDefault(g.ItemId) > AccessLevel.None ? folders[g.ItemId] : null,
                g.PrincipalType,
                g.PrincipalId,
                g.Name!,
                g.Level,
                g.ApiKey))];
    }

    /// <summary>The item access is given on; <see cref="IsItem"/> for a guide or a page (not a folder).</summary>
    private sealed record Target(Guid WorkspaceId, string Name, Guid? OwnerId, string? OwnerName, string FolderPath, string? BoundaryPath, bool IsItem);
}
