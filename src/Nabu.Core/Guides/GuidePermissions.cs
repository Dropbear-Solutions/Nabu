using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;

namespace Nabu.Core.Guides;

/// <summary>
/// SHR-01 and SHR-02: the sharing rules specific to guides. Who can see and change an item in general is
/// <see cref="PermissionRules"/> (ADR 0025).
/// </summary>
public static class GuidePermissions
{
    /// <summary>SHR-01: the highest share a member with <paramref name="role"/> can usefully receive.</summary>
    public static SharePermission MaxShare(WorkspaceRole role) =>
        WorkspacePermissions.CanRecord(role) ? SharePermission.Edit : SharePermission.View;

    /// <summary>The grant level of a share from the share dialog.</summary>
    public static AccessLevel ToLevel(SharePermission permission) => permission == SharePermission.Edit ? AccessLevel.Edit : AccessLevel.View;

    /// <summary>How a grant on a guide shows in the share dialog.</summary>
    public static SharePermission ToShare(AccessLevel level) => level >= AccessLevel.Edit ? SharePermission.Edit : SharePermission.View;

    /// <summary>
    /// SHR-02: what a share link gives. A link only ever grants viewing. A workspace link needs membership of the
    /// guide's workspace (Guests excluded: they see only what is shared with them); an "anyone" link needs nothing
    /// but the token.
    /// </summary>
    public static AccessLevel ResolveLink(LinkAccess access, bool isActive, bool isDeleted, WorkspaceRole? role) =>
        ResolveLink(access, isActive, isDeleted, role, publicLinksAllowed: true);

    /// <summary>
    /// ADM-03 (ADR 0044): as above, in a workspace that may not allow links for anyone: such a link then works as a
    /// link for the workspace's members until the workspace allows them again.
    /// </summary>
    public static AccessLevel ResolveLink(LinkAccess access, bool isActive, bool isDeleted, WorkspaceRole? role, bool publicLinksAllowed)
    {
        if (!isActive || isDeleted)
        {
            return AccessLevel.None;
        }

        return Effective(access, publicLinksAllowed) == LinkAccess.Anyone || role >= WorkspaceRole.Viewer ? AccessLevel.View : AccessLevel.None;
    }

    /// <summary>ADM-03 (ADR 0044): who a link is open to, given whether the workspace allows links for anyone.</summary>
    public static LinkAccess Effective(LinkAccess access, bool publicLinksAllowed) =>
        access == LinkAccess.Anyone && !publicLinksAllowed ? LinkAccess.Workspace : access;
}
