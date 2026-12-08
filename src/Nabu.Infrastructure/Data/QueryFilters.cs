using Microsoft.EntityFrameworkCore;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Data;

/// <summary>Named EF Core query filters: applied to every query of their entity unless the query opts out.</summary>
public static class QueryFilters
{
    /// <summary>
    /// USR-08 (ADR 0035): a deactivated membership is no membership. Every query of <c>WorkspaceMembers</c> leaves
    /// deactivated rows out, so the permission service, the current workspace, member lists, share candidates, share
    /// links, recordings and every reader added later treat a deactivated person as someone who is not a member,
    /// without having to remember to. SQL written by hand is not filtered: it says <c>[DeactivatedUtc] IS NULL</c>.
    /// </summary>
    public const string ActiveMembers = "ActiveMembers";

    /// <summary>
    /// SEC-08 (ADR 0037): a request made with a personal access token limited to one workspace, or with a workspace API
    /// key, sees only that workspace's memberships (<see cref="NabuDbContext.LimitMembershipsTo"/>). The current
    /// workspace, the permission service and every other reader then treat the person as a member of that workspace
    /// only: another workspace's routes answer 403, and its items do not exist for the request (404), as for anyone who
    /// is not a member. Without a limit, the filter leaves nothing out.
    /// </summary>
    public const string TokenWorkspace = "TokenWorkspace";

    /// <summary>
    /// ADM-03 (ADR 0044): in a workspace that does not allow Guests, a Guest's membership is no membership, wherever
    /// memberships are read, as <see cref="ActiveMembers"/> does for deactivated ones. Turning Guests back on brings
    /// their memberships, and so their access, back as they were.
    /// </summary>
    public const string GuestsAllowed = "GuestsAllowed";

    /// <summary>
    /// USR-08: memberships with the deactivated ones too, and (ADM-03) Guests of workspaces that do not allow them.
    /// Only deactivating and reactivating, the list of deactivated members and invitations (which must not bring a
    /// deactivated person back, nor add a membership that already exists) read past <see cref="ActiveMembers"/> and
    /// <see cref="GuestsAllowed"/>.
    /// </summary>
    public static IQueryable<WorkspaceMember> IncludingDeactivated(this IQueryable<WorkspaceMember> members) =>
        members.IgnoreQueryFilters([ActiveMembers, GuestsAllowed]);
}
