using Nabu.Core.Permissions;

namespace Nabu.Core.Library;

/// <summary>LIB-04: a label for items in one workspace. Names are unique in a workspace, whatever their case.</summary>
public sealed class Tag
{
    public const int NameMaxLength = 50;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The name as compared: trimmed, single spaces, upper case (invariant).</summary>
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>LIB-04: one of <see cref="Colours"/>; null shows the neutral colour.</summary>
    public string? Colour { get; set; }

    public DateTime CreatedUtc { get; set; }

    public Guid CreatedByUserId { get; set; }

    /// <summary>LIB-04: the colours a tag can have, each a pair of background and text colour readable in light and dark mode.</summary>
    public static IReadOnlyList<string> Colours { get; } = ["grey", "blue", "indigo", "purple", "pink", "red", "orange", "yellow", "green", "teal", "cyan"];

    public const int ColourMaxLength = 20;

    /// <summary>The trimmed name with runs of white space made single; null if nothing is left or it is too long.</summary>
    public static string? Clean(string? name)
    {
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length is > 0 and <= NameMaxLength && !clean.Any(char.IsControl) ? clean : null;
    }

    public static string Normalize(string cleanName) => cleanName.ToUpperInvariant();
}

/// <summary>LIB-04: a tag on an item (a guide now, a page in v1.0; ADR 0024).</summary>
public sealed class ItemTag
{
    public Guid TagId { get; set; }

    public ItemType ItemType { get; set; }

    public Guid ItemId { get; set; }
}

/// <summary>LIB-07: an item a person marked as a favourite; their favourites come first in their library.</summary>
public sealed class Favourite
{
    public Guid UserId { get; set; }

    public ItemType ItemType { get; set; }

    public Guid ItemId { get; set; }

    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// LIB-08 (ADR 0031): one deletion in the trash: the item someone deleted (a guide, or a folder with everything in
/// it). Every item deleted with it carries this entry's ID, so restoring or purging the entry restores or purges
/// exactly those items, and nothing deleted on its own before.
/// </summary>
public sealed class TrashEntry
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    /// <summary>The item that was deleted.</summary>
    public ItemType ItemType { get; set; }

    public Guid ItemId { get; set; }

    public DateTime DeletedUtc { get; set; }

    /// <summary>Who deleted it; null for guides deleted before v0.5, which did not record it.</summary>
    public Guid? DeletedByUserId { get; set; }
}
