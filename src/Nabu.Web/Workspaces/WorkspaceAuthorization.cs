using Microsoft.AspNetCore.Authorization;
using Nabu.Core.Workspaces;
using Nabu.Web.Accounts;

namespace Nabu.Web.Workspaces;

/// <summary>Authorisation policy names.</summary>
public static class Policies
{
    /// <summary>
    /// Signed in and a member of the current workspace, Guests included (USR-07): what such routes return is filtered
    /// by the permission service, so a Guest gets only what is shared with them.
    /// </summary>
    public const string WorkspaceMember = "WorkspaceMember";

    /// <summary>
    /// USR-07 (ADR 0025): Viewer or above, someone who browses and searches the library. A Guest refused by this or any
    /// other role policy gets 404: for them the library, its search and the member list do not exist.
    /// </summary>
    public const string LibraryReader = "LibraryReader";

    /// <summary>Editor or above in the current workspace: can record and create guides.</summary>
    public const string WorkspaceEditor = "WorkspaceEditor";

    /// <summary>Owner or Admin of the current workspace.</summary>
    public const string WorkspaceAdmin = "WorkspaceAdmin";

    /// <summary>Can read the guide in the <c>{guideId}</c> route value (SEC-15).</summary>
    public const string GuideView = "GuideView";

    /// <summary>COL-01 (ADR 0040): can comment on the guide in the <c>{guideId}</c> route value.</summary>
    public const string GuideComment = "GuideComment";

    /// <summary>Can change the guide in the <c>{guideId}</c> route value.</summary>
    public const string GuideEdit = "GuideEdit";

    /// <summary>Can delete or share the guide in the <c>{guideId}</c> route value.</summary>
    public const string GuideManage = "GuideManage";

    /// <summary>Made the recording in the <c>{recordingId}</c> route value and may still record in its workspace (CAP-08).</summary>
    public const string RecordingOwner = "RecordingOwner";

    /// <summary>PAG-01: can read the page in the <c>{pageId}</c> route value.</summary>
    public const string PageView = "PageView";

    /// <summary>COL-01 for pages (ADR 0074): can comment on the page in the <c>{pageId}</c> route value.</summary>
    public const string PageComment = "PageComment";

    /// <summary>PAG-01: can change the page in the <c>{pageId}</c> route value.</summary>
    public const string PageEdit = "PageEdit";

    /// <summary>PAG-01: can delete the page in the <c>{pageId}</c> route value.</summary>
    public const string PageManage = "PageManage";
}

/// <summary>Requires at least <see cref="Minimum"/> in the current workspace.</summary>
public sealed class WorkspaceRoleRequirement(WorkspaceRole minimum) : IAuthorizationRequirement
{
    public WorkspaceRole Minimum { get; } = minimum;
}

internal sealed class WorkspaceRoleHandler(CurrentWorkspace current) : AuthorizationHandler<WorkspaceRoleRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, WorkspaceRoleRequirement requirement)
    {
        if (await current.GetAsync() is { } session && session.Role >= requirement.Minimum)
        {
            // SEC-03 (ADR 0036): not before two-factor sign-in is set up, when the workspace or the server requires it.
            if (session.MustSetUpTwoFactor)
            {
                TwoFactorRequirement.Fail(context, this);
                return;
            }

            context.Succeed(requirement);
        }
    }
}
