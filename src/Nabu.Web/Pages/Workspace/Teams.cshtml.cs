using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Common;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>USR-05: admins create, rename and delete teams and choose who is in them. Teams are given access like people.</summary>
public sealed class TeamsModel(CurrentWorkspace current, TeamService teams, IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<TeamView> Teams { get; private set; } = [];

    public IReadOnlyDictionary<Guid, IReadOnlyList<TeamMemberView>> Members { get; private set; } = new Dictionary<Guid, IReadOnlyList<TeamMemberView>>();

    /// <summary>Everyone who can be put in a team.</summary>
    public IReadOnlyList<TeamMemberView> People { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        Teams = await teams.ListAsync(session.WorkspaceId, cancellationToken);
        Members = await teams.MembersAsync(session.WorkspaceId, cancellationToken);
        People = await teams.WorkspaceMembersAsync(session.WorkspaceId, cancellationToken);
        return Page();
    }

    public Task<IActionResult> OnPostCreateAsync(string? name, CancellationToken cancellationToken) =>
        RunAsync(async session => (await teams.CreateAsync(session.WorkspaceId, session.UserId, session.Role, name, cancellationToken)) is { Succeeded: false } failed
            ? OperationResult.Fail(failed.Error!)
            : OperationResult.Ok, l["Team created."], cancellationToken);

    public Task<IActionResult> OnPostRenameAsync(Guid id, string? name, CancellationToken cancellationToken) =>
        RunAsync(session => teams.RenameAsync(session.WorkspaceId, session.UserId, session.Role, id, name, cancellationToken), l["Team renamed."], cancellationToken);

    public Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken cancellationToken) =>
        RunAsync(session => teams.DeleteAsync(session.WorkspaceId, session.UserId, session.Role, id, cancellationToken), l["Team deleted."], cancellationToken);

    public Task<IActionResult> OnPostAddMemberAsync(Guid id, Guid userId, CancellationToken cancellationToken) =>
        RunAsync(session => teams.AddMemberAsync(session.WorkspaceId, session.UserId, session.Role, id, userId, cancellationToken), l["Added to the team."], cancellationToken);

    public Task<IActionResult> OnPostRemoveMemberAsync(Guid id, Guid userId, CancellationToken cancellationToken) =>
        RunAsync(session => teams.RemoveMemberAsync(session.WorkspaceId, session.UserId, session.Role, id, userId, cancellationToken), l["Removed from the team."], cancellationToken);

    private async Task<IActionResult> RunAsync(Func<WorkspaceSession, Task<OperationResult>> command, string success, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await command(session);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? success : result.Error;
        return RedirectToPage();
    }
}
