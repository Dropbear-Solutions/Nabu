using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Nabu.Core.Common;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// EXT-01 (ADR 0064): the people of the request's workspace (named by the <c>X-Nabu-Workspace</c> header), its
/// invitations and its teams, for its Owners and Admins, as on the Members and Teams pages; tokens need the
/// <c>workspace:admin</c> scope. Someone, an invitation or a team of another workspace answers 404. Refusals are
/// Problem Details with an error per field.
/// </summary>
internal static class MemberEndpoints
{
    public static RouteGroupBuilder MapMemberEndpoints(this RouteGroupBuilder api)
    {
        var members = api.MapGroup("/workspace/members").WithTags("Members").RequireAuthorization(Policies.WorkspaceAdmin);
        members.MapGet("/", ListAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ListMembers")
            .WithSummary("The workspace's members with their role and when they joined, and its deactivated members (USR-08) with when.");
        members.MapPut("/{userId:guid}/role", ChangeRoleAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ChangeMemberRole")
            .WithSummary("Gives a member another role: Guest, Viewer, Editor, Admin or Owner (only an Owner makes Owners, and the last Owner stays one). Audited.");
        members.MapPost("/{userId:guid}/deactivate", DeactivateAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("DeactivateMember")
            .WithSummary("Deactivates a member (USR-08): they lose access at once, and their guides, pages, folders and personal space go to receiverId, an active member. Audited.");
        members.MapPost("/{userId:guid}/reactivate", ReactivateAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ReactivateMember")
            .WithSummary("Gives a deactivated member their access back, with their role; what was handed over stays with whoever received it. Audited.");
        members.MapPost("/{userId:guid}/sign-out", SignOutAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("SignOutMember")
            .WithSummary("Signs a member out of every browser and browser extension without deactivating them (SEC-12): their sessions end and their extension tokens are revoked; they can sign in again. Not for yourself. Audited.");

        var invitations = api.MapGroup("/workspace/invitations").WithTags("Members").RequireAuthorization(Policies.WorkspaceAdmin);
        invitations.MapGet("/", ListInvitationsAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ListInvitations")
            .WithSummary("Invitations sent and not yet accepted, revoked or expired (they expire after seven days).");
        invitations.MapPost("/", InviteAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("InviteMember")
            .WithSummary("Invites someone by email with a role; the invitation is emailed to them and answered with 201. Audited.");
        invitations.MapDelete("/{invitationId:guid}", RevokeInvitationAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("RevokeInvitation")
            .WithSummary("Revokes an invitation that has not been accepted; its link stops working. Audited.");

        var teams = api.MapGroup("/workspace/teams").WithTags("Teams").RequireAuthorization(Policies.WorkspaceAdmin);
        teams.MapGet("/", ListTeamsAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ListTeams")
            .WithSummary("The workspace's teams (USR-05) with the people in them.");
        teams.MapPost("/", CreateTeamAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("CreateTeam")
            .WithSummary("Makes a team with a name unique in the workspace (201). Audited.");
        teams.MapPatch("/{teamId:guid}", RenameTeamAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("RenameTeam")
            .WithSummary("Renames a team. Audited.");
        teams.MapDelete("/{teamId:guid}", DeleteTeamAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("DeleteTeam")
            .WithSummary("Deletes a team; the access it was given goes with it. Audited.");
        teams.MapPut("/{teamId:guid}/members/{userId:guid}", AddTeamMemberAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("AddTeamMember")
            .WithSummary("Puts an active member of the workspace in the team. Audited.");
        teams.MapDelete("/{teamId:guid}/members/{userId:guid}", RemoveTeamMemberAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("RemoveTeamMember")
            .WithSummary("Takes someone out of the team. Audited.");
        return api;
    }

    private static async Task<Results<Ok<MembersResponse>, ForbidHttpResult>> ListAsync(
        CurrentWorkspace current,
        WorkspaceService workspaces,
        MemberDeactivationService deactivation,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var active = await workspaces.GetMembersAsync(session.WorkspaceId, cancellationToken);
        var deactivated = await deactivation.GetDeactivatedMembersAsync(session.WorkspaceId, cancellationToken);
        return TypedResults.Ok(new MembersResponse(
            [.. active.Select(m => new MemberResponse(m.UserId, m.DisplayName, m.Email, m.Role, Utc(m.JoinedUtc), null))],
            [.. deactivated.Select(m => new MemberResponse(m.UserId, m.DisplayName, m.Email, m.Role, null, Utc(m.DeactivatedUtc)))]));
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> ChangeRoleAsync(
        Guid userId,
        RoleRequest request,
        CurrentWorkspace current,
        WorkspaceService workspaces,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (!(await workspaces.GetMembersAsync(session.WorkspaceId, cancellationToken)).Any(m => m.UserId == userId))
        {
            return TypedResults.NotFound();
        }

        if (request.Role is not { } role || !Enum.IsDefined(role))
        {
            return Invalid("role", l["Choose a role."]);
        }

        var result = await workspaces.ChangeRoleAsync(session.WorkspaceId, session.UserId, userId, role, cancellationToken);
        return result.Succeeded ? TypedResults.NoContent() : Invalid("role", result.Error!);
    }

    private static async Task<Results<Ok<DeactivationResponse>, NotFound, ValidationProblem, ForbidHttpResult>> DeactivateAsync(
        Guid userId,
        DeactivateRequest request,
        CurrentWorkspace current,
        WorkspaceService workspaces,
        MemberDeactivationService deactivation,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (!(await workspaces.GetMembersAsync(session.WorkspaceId, cancellationToken)).Any(m => m.UserId == userId))
        {
            return TypedResults.NotFound();
        }

        if (request.ReceiverId is not { } receiver)
        {
            return Invalid("receiverId", l["Choose who receives their guides."]);
        }

        var result = await deactivation.DeactivateAsync(session.WorkspaceId, session.UserId, userId, receiver, cancellationToken);
        return result is { Succeeded: true, Value: { } outcome }
            ? TypedResults.Ok(new DeactivationResponse(outcome.Guides, outcome.Folders, outcome.AccountDeactivated))
            : Invalid("receiverId", result.Error!);
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> ReactivateAsync(
        Guid userId,
        CurrentWorkspace current,
        MemberDeactivationService deactivation,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (!(await deactivation.GetDeactivatedMembersAsync(session.WorkspaceId, cancellationToken)).Any(m => m.UserId == userId))
        {
            return TypedResults.NotFound();
        }

        var result = await deactivation.ReactivateAsync(session.WorkspaceId, session.UserId, userId, cancellationToken);
        return result.Succeeded ? TypedResults.NoContent() : Invalid("userId", result.Error!);
    }

    /// <summary>SEC-12 (ADR 0075): ends every sign-in of a member, as the Members page does.</summary>
    private static async Task<Results<Ok<SignOutResponse>, NotFound, ValidationProblem, ForbidHttpResult>> SignOutAsync(
        Guid userId,
        CurrentWorkspace current,
        WorkspaceService workspaces,
        MemberDeactivationService deactivation,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (!(await workspaces.GetMembersAsync(session.WorkspaceId, cancellationToken)).Any(m => m.UserId == userId))
        {
            return TypedResults.NotFound();
        }

        var result = await deactivation.SignOutAsync(session.WorkspaceId, session.UserId, userId, cancellationToken);
        return result is { Succeeded: true, Value: { } outcome }
            ? TypedResults.Ok(new SignOutResponse(outcome.Sessions))
            : Invalid("userId", result.Error!);
    }

    private static async Task<Results<Ok<IReadOnlyList<InvitationResponse>>, ForbidHttpResult>> ListInvitationsAsync(
        CurrentWorkspace current,
        WorkspaceService workspaces,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var pending = await workspaces.GetPendingInvitationsAsync(session.WorkspaceId, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<InvitationResponse>>([.. pending.Select(InvitationResponse.From)]);
    }

    private static async Task<Results<Created<InvitationResponse>, ValidationProblem, ForbidHttpResult>> InviteAsync(
        InviteRequest request,
        CurrentWorkspace current,
        WorkspaceService workspaces,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (request.Role is not { } role || !Enum.IsDefined(role))
        {
            return Invalid("role", l["Choose a role."]);
        }

        var result = await workspaces.InviteAsync(session.WorkspaceId, session.UserId, request.Email ?? string.Empty, role, cancellationToken);
        if (!result.Succeeded)
        {
            return Invalid("email", result.Error!);
        }

        var invitation = (await workspaces.GetPendingInvitationsAsync(session.WorkspaceId, cancellationToken))
            .Where(i => string.Equals(i.Email, request.Email?.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.CreatedUtc).First();
        return TypedResults.Created($"/api/v1/workspace/invitations/{invitation.Id}", InvitationResponse.From(invitation));
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> RevokeInvitationAsync(
        Guid invitationId,
        CurrentWorkspace current,
        WorkspaceService workspaces,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (!(await workspaces.GetPendingInvitationsAsync(session.WorkspaceId, cancellationToken)).Any(i => i.Id == invitationId))
        {
            return TypedResults.NotFound();
        }

        var result = await workspaces.RevokeInvitationAsync(session.WorkspaceId, session.UserId, invitationId, cancellationToken);
        return result.Succeeded ? TypedResults.NoContent() : Invalid("invitationId", result.Error!);
    }

    private static async Task<Results<Ok<IReadOnlyList<TeamResponse>>, ForbidHttpResult>> ListTeamsAsync(
        CurrentWorkspace current,
        TeamService teams,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var list = await teams.ListAsync(session.WorkspaceId, cancellationToken);
        var people = await teams.MembersAsync(session.WorkspaceId, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<TeamResponse>>([.. list.Select(t => new TeamResponse(
            t.Id,
            t.Name,
            [.. people.GetValueOrDefault(t.Id, []).Select(p => new TeamMemberResponse(p.UserId, p.DisplayName, p.Role))]))]);
    }

    private static async Task<Results<Created<TeamResponse>, ValidationProblem, ForbidHttpResult>> CreateTeamAsync(
        TeamRequest request,
        CurrentWorkspace current,
        TeamService teams,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var result = await teams.CreateAsync(session.WorkspaceId, session.UserId, session.Role, request.Name, cancellationToken);
        return result is { Succeeded: true, Value: var id }
            ? TypedResults.Created($"/api/v1/workspace/teams/{id}", new TeamResponse(id, request.Name!.Trim(), []))
            : Invalid("name", result.Error!);
    }

    private static Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> RenameTeamAsync(
        Guid teamId, TeamRequest request, CurrentWorkspace current, TeamService teams, CancellationToken cancellationToken) =>
        OnTeamAsync(teamId, current, teams, "name", s => teams.RenameAsync(s.WorkspaceId, s.UserId, s.Role, teamId, request.Name, cancellationToken), cancellationToken);

    private static Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> DeleteTeamAsync(
        Guid teamId, CurrentWorkspace current, TeamService teams, CancellationToken cancellationToken) =>
        OnTeamAsync(teamId, current, teams, "teamId", s => teams.DeleteAsync(s.WorkspaceId, s.UserId, s.Role, teamId, cancellationToken), cancellationToken);

    private static Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> AddTeamMemberAsync(
        Guid teamId, Guid userId, CurrentWorkspace current, TeamService teams, CancellationToken cancellationToken) =>
        OnTeamAsync(teamId, current, teams, "userId", s => teams.AddMemberAsync(s.WorkspaceId, s.UserId, s.Role, teamId, userId, cancellationToken), cancellationToken);

    private static Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> RemoveTeamMemberAsync(
        Guid teamId, Guid userId, CurrentWorkspace current, TeamService teams, CancellationToken cancellationToken) =>
        OnTeamAsync(teamId, current, teams, "userId", s => teams.RemoveMemberAsync(s.WorkspaceId, s.UserId, s.Role, teamId, userId, cancellationToken), cancellationToken);

    /// <summary>A change to one of the workspace's teams; a team of another workspace answers 404.</summary>
    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> OnTeamAsync(
        Guid teamId,
        CurrentWorkspace current,
        TeamService teams,
        string field,
        Func<WorkspaceSession, Task<OperationResult>> change,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (!(await teams.ListAsync(session.WorkspaceId, cancellationToken)).Any(t => t.Id == teamId))
        {
            return TypedResults.NotFound();
        }

        var result = await change(session);
        return result.Succeeded ? TypedResults.NoContent() : Invalid(field, result.Error!);
    }

    private static ValidationProblem Invalid(string field, string error) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

internal sealed record MemberResponse(Guid UserId, string Name, string Email, WorkspaceRole Role, DateTime? JoinedUtc, DateTime? DeactivatedUtc);

internal sealed record MembersResponse(IReadOnlyList<MemberResponse> Members, IReadOnlyList<MemberResponse> Deactivated);

internal sealed record RoleRequest(WorkspaceRole? Role);

internal sealed record DeactivateRequest(Guid? ReceiverId);

/// <summary>What a deactivation handed over.</summary>
internal sealed record DeactivationResponse(int GuidesHandedOver, int FoldersHandedOver, bool AccountDeactivated);

/// <summary>SEC-12: how many browser sessions a sign-out ended (extension sign-ins are revoked as well).</summary>
internal sealed record SignOutResponse(int SessionsEnded);

internal sealed record InviteRequest(string? Email, WorkspaceRole? Role);

internal sealed record InvitationResponse(Guid Id, string Email, WorkspaceRole Role, string InvitedBy, DateTime CreatedUtc, DateTime ExpiresUtc)
{
    public static InvitationResponse From(InvitationView view) =>
        new(view.Id, view.Email, view.Role, view.InvitedBy, DateTime.SpecifyKind(view.CreatedUtc, DateTimeKind.Utc), DateTime.SpecifyKind(view.ExpiresUtc, DateTimeKind.Utc));
}

internal sealed record TeamRequest(string? Name);

internal sealed record TeamMemberResponse(Guid UserId, string Name, WorkspaceRole Role);

internal sealed record TeamResponse(Guid Id, string Name, IReadOnlyList<TeamMemberResponse> Members);
