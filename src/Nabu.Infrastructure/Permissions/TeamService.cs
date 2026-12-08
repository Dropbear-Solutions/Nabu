using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Permissions;

/// <summary>A team and how many people are in it.</summary>
public sealed record TeamView(Guid Id, string Name, int Members);

/// <summary>A person in a team.</summary>
public sealed record TeamMemberView(Guid UserId, string DisplayName, string? Email, WorkspaceRole Role);

/// <summary>
/// USR-05 (ADR 0025): teams group members of one workspace so access can be given to all of them at once. Admins
/// create, rename and delete teams and choose who is in them; a deleted team's access goes with it. Only active members
/// of the workspace can be in a team.
/// </summary>
public sealed class TeamService(NabuDbContext db, IPermissionService permissions, IDomainEvents events, TimeProvider time, IStringLocalizer l)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<TeamView>> ListAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var teams = await db.Teams.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId)
            .Select(t => new TeamView(t.Id, t.Name, db.TeamMembers.Count(m => m.TeamId == t.Id)))
            .ToListAsync(cancellationToken);
        return [.. teams.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The people in the teams of a workspace, by team.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<TeamMemberView>>> MembersAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var rows = await (from tm in db.TeamMembers.AsNoTracking()
                          join t in db.Teams.AsNoTracking() on tm.TeamId equals t.Id
                          join u in db.Users.AsNoTracking() on tm.UserId equals u.Id
                          join m in db.WorkspaceMembers.AsNoTracking() on new { t.WorkspaceId, tm.UserId } equals new { m.WorkspaceId, m.UserId }
                          where t.WorkspaceId == workspaceId
                          select new { tm.TeamId, u.Id, u.DisplayName, u.Email, m.Role })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.TeamId).ToDictionary(
            g => g.Key,
            g => (IReadOnlyList<TeamMemberView>)[.. g.Select(r => new TeamMemberView(r.Id, r.DisplayName, r.Email, r.Role)).OrderBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)]);
    }

    /// <summary>
    /// The active members of a workspace, who can be put in its teams, by name. SEC-08 (ADR 0037): API keys' service
    /// accounts are not people and are never in teams.
    /// </summary>
    public async Task<IReadOnlyList<TeamMemberView>> WorkspaceMembersAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var rows = await (from m in db.WorkspaceMembers.AsNoTracking()
                          join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                          where m.WorkspaceId == workspaceId && m.DeactivatedUtc == null && !u.IsServiceAccount
                          select new TeamMemberView(u.Id, u.DisplayName, u.Email, m.Role))
            .ToListAsync(cancellationToken);
        return [.. rows.OrderBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
    }

    public async Task<OperationResult<Guid>> CreateAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, string? name, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageMembers(role))
        {
            return OperationResult<Guid>.Fail(l["Only admins can manage teams."]);
        }

        if (CleanName(name) is not { } clean)
        {
            return OperationResult<Guid>.Fail(l["Enter a team name of up to {0} characters.", Team.NameMaxLength]);
        }

        if (await db.Teams.AnyAsync(t => t.WorkspaceId == workspaceId && t.Name == clean, cancellationToken))
        {
            return OperationResult<Guid>.Fail(l["There is already a team called {0}.", clean]);
        }

        var team = new Team { WorkspaceId = workspaceId, Name = clean, CreatedUtc = Now, CreatedByUserId = actorId };
        db.Teams.Add(team);
        events.Raise(new TeamCreated(team.Id, clean) { WorkspaceId = workspaceId, ActorUserId = actorId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return OperationResult<Guid>.Fail(l["There is already a team called {0}.", clean]);
        }

        return OperationResult<Guid>.Ok(team.Id);
    }

    public async Task<OperationResult> RenameAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, Guid teamId, string? name, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageMembers(role))
        {
            return OperationResult.Fail(l["Only admins can manage teams."]);
        }

        var team = await db.Teams.SingleOrDefaultAsync(t => t.Id == teamId && t.WorkspaceId == workspaceId, cancellationToken);
        if (team is null)
        {
            return OperationResult.Fail(l["That team no longer exists."]);
        }

        if (CleanName(name) is not { } clean)
        {
            return OperationResult.Fail(l["Enter a team name of up to {0} characters.", Team.NameMaxLength]);
        }

        if (string.Equals(clean, team.Name, StringComparison.Ordinal))
        {
            return OperationResult.Ok;
        }

        if (await db.Teams.AnyAsync(t => t.WorkspaceId == workspaceId && t.Id != teamId && t.Name == clean, cancellationToken))
        {
            return OperationResult.Fail(l["There is already a team called {0}.", clean]);
        }

        var previous = team.Name;
        team.Name = clean;
        events.Raise(new TeamRenamed(teamId, clean, previous) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>Deletes a team; the access it was given goes with it, so its members keep only their own.</summary>
    public async Task<OperationResult> DeleteAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, Guid teamId, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageMembers(role))
        {
            return OperationResult.Fail(l["Only admins can manage teams."]);
        }

        var team = await db.Teams.AsNoTracking().SingleOrDefaultAsync(t => t.Id == teamId && t.WorkspaceId == workspaceId, cancellationToken);
        if (team is null)
        {
            return OperationResult.Fail(l["That team no longer exists."]);
        }

        await db.InTransactionAsync(async ct =>
        {
            await db.Grants.Where(g => g.PrincipalType == PrincipalType.Team && g.PrincipalId == teamId).ExecuteDeleteAsync(ct);
            var deleted = await db.Teams.Where(t => t.Id == teamId).ExecuteDeleteAsync(ct);
            events.Raise(new TeamDeleted(teamId, team.Name) { WorkspaceId = workspaceId, ActorUserId = actorId });
            return deleted;
        }, cancellationToken);
        permissions.Forget();
        return OperationResult.Ok;
    }

    public async Task<OperationResult> AddMemberAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageMembers(role))
        {
            return OperationResult.Fail(l["Only admins can manage teams."]);
        }

        var team = await db.Teams.AsNoTracking().SingleOrDefaultAsync(t => t.Id == teamId && t.WorkspaceId == workspaceId, cancellationToken);
        if (team is null)
        {
            return OperationResult.Fail(l["That team no longer exists."]);
        }

        if (!await db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId && m.DeactivatedUtc == null, cancellationToken)
            || await db.Users.AnyAsync(u => u.Id == userId && u.IsServiceAccount, cancellationToken))
        {
            return OperationResult.Fail(l["That person is not a member of this workspace."]);
        }

        if (await db.TeamMembers.AnyAsync(m => m.TeamId == teamId && m.UserId == userId, cancellationToken))
        {
            return OperationResult.Ok;
        }

        db.TeamMembers.Add(new TeamMember { TeamId = teamId, UserId = userId, AddedUtc = Now });
        events.Raise(new TeamMemberAdded(teamId, team.Name, userId) { WorkspaceId = workspaceId, ActorUserId = actorId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Added twice at the same moment: once is enough.
            db.ChangeTracker.Clear();
        }

        permissions.Forget();
        return OperationResult.Ok;
    }

    public async Task<OperationResult> RemoveMemberAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageMembers(role))
        {
            return OperationResult.Fail(l["Only admins can manage teams."]);
        }

        var team = await db.Teams.AsNoTracking().SingleOrDefaultAsync(t => t.Id == teamId && t.WorkspaceId == workspaceId, cancellationToken);
        if (team is null)
        {
            return OperationResult.Fail(l["That team no longer exists."]);
        }

        await db.InTransactionAsync(async ct =>
        {
            var removed = await db.TeamMembers.Where(m => m.TeamId == teamId && m.UserId == userId).ExecuteDeleteAsync(ct);
            if (removed > 0)
            {
                events.Raise(new TeamMemberRemoved(teamId, team.Name, userId) { WorkspaceId = workspaceId, ActorUserId = actorId });
            }

            return removed;
        }, cancellationToken);
        permissions.Forget();
        return OperationResult.Ok;
    }

    /// <summary>The trimmed name with runs of white space made single; null if nothing is left, it is too long or it holds control characters.</summary>
    public static string? CleanName(string? name)
    {
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length is > 0 and <= Team.NameMaxLength && !clean.Any(char.IsControl) ? clean : null;
    }
}
