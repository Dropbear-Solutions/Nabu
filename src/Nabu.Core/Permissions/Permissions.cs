using Nabu.Core.Workspaces;

namespace Nabu.Core.Permissions;

/// <summary>The kinds of item permissions apply to. Stored as numbers: never renumber.</summary>
public enum ItemType
{
    Folder = 0,
    Guide = 1,

    /// <summary>PAG-01 (v1.0).</summary>
    Page = 2,
}

/// <summary>Who a grant is for. Stored as numbers: never renumber.</summary>
public enum PrincipalType
{
    User = 0,

    /// <summary>USR-05.</summary>
    Team = 1,
}

/// <summary>
/// USR-06: what someone may do with an item, from least to most. Stored in grants as numbers: never renumber. Each
/// level includes the ones below it.
/// </summary>
public enum AccessLevel
{
    /// <summary>The item does not exist for this person: every request answers 404.</summary>
    None = 0,

    /// <summary>Read it, with flattened (redacted) images only.</summary>
    View = 1,

    /// <summary>COL-01: also comment on it.</summary>
    Comment = 2,

    /// <summary>Change its content; for a folder, also add items to it.</summary>
    Edit = 3,

    /// <summary>Also share it, change its permissions, move, delete and restore it, and transfer its ownership.</summary>
    Manage = 4,
}

/// <summary>An item: a folder, a guide or a page.</summary>
public readonly record struct ItemRef(ItemType Type, Guid Id)
{
    public static ItemRef Guide(Guid id) => new(ItemType.Guide, id);

    /// <summary>PAG-01 (ADR 0059).</summary>
    public static ItemRef Page(Guid id) => new(ItemType.Page, id);

    public static ItemRef Folder(Guid id) => new(ItemType.Folder, id);
}

/// <summary>One folder on the way from the workspace's top level down to an item.</summary>
public sealed record FolderNode(Guid Id, bool IsRestricted);

/// <summary>
/// Everything the permission rule needs about one person and one item, loaded in one query by the permission
/// service (ADR 0025).
/// </summary>
/// <param name="Role">The person's role in the item's workspace, or null if they are not a member.</param>
/// <param name="IsOwner">Whether the person owns the item (recorded or created it, or was given ownership).</param>
/// <param name="Folders">
/// The folders from the top level down to the one holding the item; for a folder, down to the folder itself.
/// </param>
/// <param name="Grants">
/// The highest level granted to the person, directly or through a team, on each item: the item itself and any folder
/// of <paramref name="Folders"/>. Items without a grant are left out.
/// </param>
public sealed record PermissionFacts(
    WorkspaceRole? Role,
    bool IsOwner,
    IReadOnlyList<FolderNode> Folders,
    IReadOnlyDictionary<Guid, AccessLevel> Grants,
    Guid ItemId,
    bool IsDeleted = false);

/// <summary>
/// USR-05 to USR-07 and ADR 0025 (decided by the maintainer on 2026-12-07): who can do what with an item.
/// <list type="bullet">
/// <item>No membership of the item's workspace: nothing, whatever grants say. A deleted item: nothing.</item>
/// <item>Owners and Admins: Manage everywhere, Restricted folders and personal spaces included.</item>
/// <item>Role default, outside Restricted folders only: Editors and Viewers can View. Guests get nothing.</item>
/// <item>The item's owner: Manage.</item>
/// <item>Grants to the person or their teams, on the item or on a folder above it, inherited downwards. A Restricted
/// folder stops what comes from above it: inside it only grants on it or below it count, and no role default.</item>
/// <item>The highest of these counts, capped by the role: Viewers and Guests reach at most Comment.</item>
/// <item>There are no deny rules.</item>
/// </list>
/// </summary>
public static class PermissionRules
{
    public static AccessLevel Resolve(PermissionFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Role is not { } role || facts.IsDeleted)
        {
            return AccessLevel.None;
        }

        if (role >= WorkspaceRole.Admin)
        {
            return AccessLevel.Manage;
        }

        // Only folders at or below the nearest Restricted folder pass their grants down.
        var boundary = LastRestricted(facts.Folders);
        var level = boundary < 0 && role is WorkspaceRole.Editor or WorkspaceRole.Viewer ? AccessLevel.View : AccessLevel.None;

        if (facts.IsOwner)
        {
            level = AccessLevel.Manage;
        }

        level = Max(level, facts.Grants.GetValueOrDefault(facts.ItemId));
        for (var i = Math.Max(boundary, 0); i < facts.Folders.Count; i++)
        {
            level = Max(level, facts.Grants.GetValueOrDefault(facts.Folders[i].Id));
        }

        return Min(level, Cap(role));
    }

    /// <summary>The most a person with <paramref name="role"/> can ever be given on an item.</summary>
    public static AccessLevel Cap(WorkspaceRole role) => role >= WorkspaceRole.Editor ? AccessLevel.Manage : AccessLevel.Comment;

    /// <summary>
    /// LIB-03: whether someone may create items in a folder: Editors and above, in a folder they can edit, or in any
    /// folder outside Restricted folders (the Editor default).
    /// </summary>
    public static bool CanCreateIn(PermissionFacts folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (folder.Role is not { } role || folder.IsDeleted || !WorkspacePermissions.CanRecord(role))
        {
            return false;
        }

        return LastRestricted(folder.Folders) < 0 || Resolve(folder) >= AccessLevel.Edit;
    }

    /// <summary>PRV-07: only Owners and Admins ever see an unredacted original screenshot.</summary>
    public static bool CanSeeOriginals(WorkspaceRole? role) => role >= WorkspaceRole.Admin;

    private static int LastRestricted(IReadOnlyList<FolderNode> folders)
    {
        for (var i = folders.Count - 1; i >= 0; i--)
        {
            if (folders[i].IsRestricted)
            {
                return i;
            }
        }

        return -1;
    }

    private static AccessLevel Max(AccessLevel a, AccessLevel b) => a >= b ? a : b;

    private static AccessLevel Min(AccessLevel a, AccessLevel b) => a <= b ? a : b;
}
