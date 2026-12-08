namespace Nabu.Core.Workspaces;

/// <summary>
/// USR-03: what each workspace role may do. Owners and Admins manage members and settings; Admins cannot touch
/// Owners or create them; Editors record guides; Viewers only read what is shared with them (ADR 0003).
/// </summary>
public static class WorkspacePermissions
{
    public static bool CanManageMembers(WorkspaceRole actor) => actor >= WorkspaceRole.Admin;

    public static bool CanManageSettings(WorkspaceRole actor) => actor >= WorkspaceRole.Admin;

    public static bool CanRecord(WorkspaceRole actor) => actor >= WorkspaceRole.Editor;

    /// <summary>
    /// USR-08 (ADR 0035): who can be given a deactivated member's content. They become the owner of guides and manage
    /// folders, which only Editors and above can do in full (a Viewer's level is capped at Comment).
    /// </summary>
    public static bool CanReceiveContent(WorkspaceRole role) => role >= WorkspaceRole.Editor;

    /// <summary>Roles <paramref name="actor"/> may give in an invitation or a role change.</summary>
    public static bool CanGrant(WorkspaceRole actor, WorkspaceRole role) =>
        actor == WorkspaceRole.Owner || (actor == WorkspaceRole.Admin && role <= WorkspaceRole.Admin);

    /// <summary>Whether <paramref name="actor"/> may change the role of, or remove, a member who has <paramref name="target"/>.</summary>
    public static bool CanManage(WorkspaceRole actor, WorkspaceRole target) =>
        actor == WorkspaceRole.Owner || (actor == WorkspaceRole.Admin && target != WorkspaceRole.Owner);

    /// <summary>Roles <paramref name="actor"/> can choose from when inviting or changing a role, most privileged first; Guests (USR-07) last.</summary>
    public static IReadOnlyList<WorkspaceRole> GrantableRoles(WorkspaceRole actor) =>
        [.. Enum.GetValues<WorkspaceRole>().Where(r => CanGrant(actor, r)).OrderDescending()];
}
