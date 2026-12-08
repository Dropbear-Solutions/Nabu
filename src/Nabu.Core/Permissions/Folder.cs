namespace Nabu.Core.Permissions;

/// <summary>What a folder is for. Stored as numbers: never renumber.</summary>
public enum FolderKind
{
    /// <summary>A folder of the workspace, in the library's tree (LIB-03).</summary>
    Shared = 0,

    /// <summary>
    /// One person's own space, Restricted, managed by that person (ADR 0025). Guides that were "private to their owner"
    /// in v0.1 live here, so nobody new can see them after the upgrade.
    /// </summary>
    Personal = 1,
}

/// <summary>
/// LIB-03 and USR-06: a folder of guides and pages, nested by <see cref="ParentId"/>. <see cref="Path"/> lists the IDs
/// from the top level down to this folder, so a folder's subtree is one prefix query and its ancestors are in the path
/// itself (ADR 0026).
/// </summary>
public sealed class Folder
{
    public const int NameMaxLength = 200;

    /// <summary>How deep folders may nest, so a path always fits its column.</summary>
    public const int MaxDepth = 10;

    /// <summary>"/" and, per level, 32 hexadecimal digits and "/".</summary>
    public const int PathMaxLength = 1 + (MaxDepth * 33);

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public Guid? ParentId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary><c>/{id}/{id}/…/</c> from the top level down to this folder, IDs as 32 lower-case hex digits.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// The path of the nearest Restricted folder at or above this one, or null if there is none. Grants on folders
    /// above it do not reach this folder, and neither do role defaults (ADR 0025). Kept in step on every move.
    /// </summary>
    public string? BoundaryPath { get; set; }

    public FolderKind Kind { get; set; }

    /// <summary>For a personal folder, whose it is.</summary>
    public Guid? OwnerUserId { get; set; }

    /// <summary>USR-06: stops the role defaults and the grants from above; only grants on it or below it count.</summary>
    public bool IsRestricted { get; set; }

    /// <summary>COL-04 (v1.0): approvals needed before a guide here is published. 0 means none.</summary>
    public int RequiredApprovals { get; set; }

    public DateTime CreatedUtc { get; set; }

    public Guid CreatedByUserId { get; set; }

    /// <summary>LIB-08: in the trash since then.</summary>
    public DateTime? DeletedUtc { get; set; }

    /// <summary>LIB-08: the trash entry it was deleted with (on its own or with a folder above it).</summary>
    public Guid? TrashEntryId { get; set; }

    public byte[] RowVersion { get; set; } = [];

    /// <summary>How deep the folder is: 1 at the top level.</summary>
    public int Depth => DepthOf(Path);

    /// <summary>The path segment for a folder ID.</summary>
    public static string Segment(Guid id) => id.ToString("N");

    /// <summary>The depth of a folder with <paramref name="path"/>: 1 at the top level.</summary>
    public static int DepthOf(string path) => (path ?? string.Empty).Count(c => c == '/') - 1;

    /// <summary>LIB-03: the trimmed name with runs of white space made single; null if nothing is left, it is too long or it holds control characters.</summary>
    public static string? CleanName(string? name)
    {
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length is > 0 and <= NameMaxLength && !clean.Any(char.IsControl) ? clean : null;
    }

    /// <summary>The path of a child of a folder with <paramref name="parentPath"/> (null for a top-level folder).</summary>
    public static string PathFor(string? parentPath, Guid id) => (parentPath ?? "/") + Segment(id) + "/";

    /// <summary>The IDs in a path, from the top level down.</summary>
    public static IReadOnlyList<Guid> IdsIn(string path) =>
        [.. (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => Guid.ParseExact(s, "N"))];
}

/// <summary>
/// USR-06: gives a person or a team a level on an item (a folder, a guide or a page). A grant on a folder reaches
/// everything below it, down to the next Restricted folder. There are no deny grants (ADR 0025).
/// </summary>
public sealed class Grant
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public ItemType ItemType { get; set; }

    public Guid ItemId { get; set; }

    public PrincipalType PrincipalType { get; set; }

    public Guid PrincipalId { get; set; }

    public AccessLevel Level { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedUtc { get; set; }
}

/// <summary>USR-05: a group of members of one workspace, which can be given grants.</summary>
public sealed class Team
{
    public const int NameMaxLength = 100;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public string Name { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    public Guid CreatedByUserId { get; set; }
}

public sealed class TeamMember
{
    public Guid TeamId { get; set; }

    public Guid UserId { get; set; }

    public DateTime AddedUtc { get; set; }
}
