using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Accounts;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// USR-02 to USR-04: members, roles and invitations (Owners and Admins; see the /Workspace folder policy). USR-08:
/// deactivating a member, with their content given to someone else, and reactivating them. ADM-09: downloading a
/// member's data, and erasing it (Owners), for someone who belongs to this workspace only.
/// </summary>
[EnableRateLimiting(RateLimits.Email)]
public sealed class MembersModel(
    WorkspaceService workspaces,
    MemberDeactivationService deactivation,
    PersonalDataService personalData,
    RecentSignIn recent,
    CurrentWorkspace current,
    IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InviteInput Invite { get; set; } = new();

    public WorkspaceSession Session { get; private set; } = null!;

    public IReadOnlyList<MemberView> Members { get; private set; } = [];

    public IReadOnlyList<InvitationView> Invitations { get; private set; } = [];

    /// <summary>USR-08: members deactivated in this workspace, listed apart.</summary>
    public IReadOnlyList<DeactivatedMemberView> DeactivatedMembers { get; private set; } = [];

    /// <summary>USR-08: who can receive a deactivated member's content: active Editors, Admins and Owners.</summary>
    public IReadOnlyList<MemberView> Receivers => [.. Members.Where(m => WorkspacePermissions.CanReceiveContent(m.Role))];

    public IReadOnlyList<WorkspaceRole> GrantableRoles => WorkspacePermissions.GrantableRoles(Session.Role);

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken) =>
        await LoadAsync(cancellationToken) ? Page() : Forbid();

    public async Task<IActionResult> OnPostInviteAsync(CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await workspaces.InviteAsync(Session.WorkspaceId, Session.UserId, Invite.Email, Invite.Role, cancellationToken);
        return Done(result, l["Invitation sent to {0}.", Invite.Email.Trim()]);
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid invitationId, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        return Done(await workspaces.RevokeInvitationAsync(Session.WorkspaceId, Session.UserId, invitationId, cancellationToken), l["Invitation withdrawn."]);
    }

    public async Task<IActionResult> OnPostChangeRoleAsync(Guid userId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        return Done(await workspaces.ChangeRoleAsync(Session.WorkspaceId, Session.UserId, userId, role, cancellationToken), l["Role changed."]);
    }

    public async Task<IActionResult> OnPostRemoveAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        return Done(await workspaces.RemoveMemberAsync(Session.WorkspaceId, Session.UserId, userId, cancellationToken), l["Member removed."]);
    }

    /// <summary>
    /// USR-08 (ADR 0035): deactivates a member and gives their content to <paramref name="receiverId"/>. ADM-09: with
    /// <paramref name="erase"/>, an Owner then erases their data in the same request, after typing their email address
    /// to confirm; what would stop the erasure is checked first, so nothing is done when it cannot be.
    /// </summary>
    public async Task<IActionResult> OnPostDeactivateAsync(Guid userId, Guid receiverId, bool erase, string? confirmEmail, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        if (erase)
        {
            var member = Members.SingleOrDefault(m => m.UserId == userId);
            if (Session.Role != WorkspaceRole.Owner || member is null)
            {
                return Done(OperationResult.Fail(l["Only a workspace's owners can erase a member's data."]), string.Empty);
            }

            if (!string.Equals(confirmEmail?.Trim(), member.Email, StringComparison.OrdinalIgnoreCase))
            {
                return Done(OperationResult.Fail(l["Type {0}'s email address to confirm.", member.DisplayName]), string.Empty);
            }

            var check = await personalData.CheckAsync(userId, Session.WorkspaceId, cancellationToken, handingOver: true);
            if (!check.CanErase)
            {
                return Done(OperationResult.Fail(string.Join(" ", check.Blockers)), string.Empty);
            }
        }

        var result = await deactivation.DeactivateAsync(Session.WorkspaceId, Session.UserId, userId, receiverId, cancellationToken);
        if (!result.Succeeded)
        {
            return Done(OperationResult.Fail(result.Error!), string.Empty);
        }

        var done = result.Value!;
        if (erase)
        {
            var erased = await personalData.EraseAsync(userId, Session.UserId, UserErased.ByWorkspaceOwner, Session.WorkspaceId, cancellationToken);
            return erased.Succeeded
                ? Done(OperationResult.Ok, l["{0} was deactivated and their data erased. {1} now has their guides and personal space.", done.DisplayName, done.ReceiverName])
                : Done(OperationResult.Fail(l["{0} was deactivated, but their data could not be erased: {1}", done.DisplayName, erased.Error!]), string.Empty);
        }

        return Done(OperationResult.Ok, done.AccountDeactivated
            ? l["{0} was deactivated and can no longer sign in, as this was their only workspace. {1} now has their guides and personal space.", done.DisplayName, done.ReceiverName]
            : l["{0} was deactivated. {1} now has their guides and personal space.", done.DisplayName, done.ReceiverName]);
    }

    /// <summary>
    /// ADM-09 (ADR 0044): an Owner or Admin downloads the data of a member they manage (active or deactivated) who
    /// belongs to this workspace only, as the zip the person would download themselves. The audit entry names who
    /// downloaded it. NFR-09 (ADR 0073): this needs a recent sign-in.
    /// </summary>
    public async Task<IActionResult> OnGetDownloadDataAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Workspace/Members"));
        }

        var manageable = Members.Where(CanManage).Select(m => m.UserId).Concat(DeactivatedMembers.Where(CanManage).Select(m => m.UserId));
        if (!manageable.Contains(userId))
        {
            return Done(OperationResult.Fail(l["You can download the data of members you manage only."]), string.Empty);
        }

        if (await personalData.RefuseForWorkspaceAsync(userId, Session.WorkspaceId, cancellationToken) is { } refusal)
        {
            return Done(OperationResult.Fail(refusal), string.Empty);
        }

        Response.ContentType = "application/zip";
        Response.Headers.ContentDisposition = $"attachment; filename=\"nabu-member-data-{DateTime.UtcNow:yyyyMMdd}.zip\"";
        Response.Headers.CacheControl = "no-store";
        await personalData.ExportAsync(userId, Response.Body, Session.UserId, UserDataExported.ByWorkspaceAdmin, Session.WorkspaceId, cancellationToken);
        return new EmptyResult();
    }

    /// <summary>SEC-12 (ADR 0075): signs a member out of every browser and browser extension without deactivating them.</summary>
    public async Task<IActionResult> OnPostSignOutAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        var result = await deactivation.SignOutAsync(Session.WorkspaceId, Session.UserId, userId, cancellationToken);
        return result.Succeeded
            ? Done(OperationResult.Ok, l["{0} is signed out of every browser and browser extension. They can sign in again.", result.Value!.DisplayName])
            : Done(OperationResult.Fail(result.Error!), string.Empty);
    }

    /// <summary>USR-08 (ADR 0035): gives a deactivated member their membership back, with their role.</summary>
    public async Task<IActionResult> OnPostReactivateAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        var result = await deactivation.ReactivateAsync(Session.WorkspaceId, Session.UserId, userId, cancellationToken);
        if (!result.Succeeded)
        {
            return Done(OperationResult.Fail(result.Error!), string.Empty);
        }

        return Done(OperationResult.Ok, result.Value!.AccountReactivated
            ? l["{0} was reactivated and can sign in again.", result.Value.DisplayName]
            : l["{0} was reactivated.", result.Value.DisplayName]);
    }

    /// <summary>
    /// ADM-09 (ADR 0044): a workspace's Owner erases a deactivated member who belongs to no other workspace, after typing
    /// their email address to confirm.
    /// </summary>
    public async Task<IActionResult> OnPostEraseAsync(Guid userId, string? confirmEmail, CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        var member = DeactivatedMembers.SingleOrDefault(m => m.UserId == userId);
        if (Session.Role != WorkspaceRole.Owner || member is null)
        {
            return Done(OperationResult.Fail(l["Only a workspace's owners can erase a deactivated member's data."]), string.Empty);
        }

        if (!string.Equals(confirmEmail?.Trim(), member.Email, StringComparison.OrdinalIgnoreCase))
        {
            return Done(OperationResult.Fail(l["Type {0}'s email address to confirm.", member.DisplayName]), string.Empty);
        }

        var result = await personalData.EraseAsync(userId, Session.UserId, UserErased.ByWorkspaceOwner, Session.WorkspaceId, cancellationToken);
        return Done(result, l["{0}'s data was erased.", member.DisplayName]);
    }

    public bool CanManage(MemberView member) =>
        member.UserId != Session.UserId && WorkspacePermissions.CanManage(Session.Role, member.Role);

    public bool CanManage(DeactivatedMemberView member) =>
        member.UserId != Session.UserId && WorkspacePermissions.CanManage(Session.Role, member.Role);

    private RedirectToPageResult Done(OperationResult result, string success)
    {
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? success : result.Error;
        return RedirectToPage();
    }

    private async Task<bool> LoadAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return false;
        }

        Session = session;
        Members = await workspaces.GetMembersAsync(session.WorkspaceId, cancellationToken);
        Invitations = await workspaces.GetPendingInvitationsAsync(session.WorkspaceId, cancellationToken);
        DeactivatedMembers = await deactivation.GetDeactivatedMembersAsync(session.WorkspaceId, cancellationToken);
        return true;
    }
}

public sealed class InviteInput
{
    [Required]
    [EmailAddress]
    [StringLength(Invitation.EmailMaxLength)]
    [Display(Name = "Email")]
    public string Email { get; set; } = string.Empty;

    [Display(Name = "Role")]
    public WorkspaceRole Role { get; set; } = WorkspaceRole.Editor;
}
