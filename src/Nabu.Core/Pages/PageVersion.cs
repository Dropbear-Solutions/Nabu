using Nabu.Core.Guides;

namespace Nabu.Core.Pages;

/// <summary>
/// EDT-12 for pages (ADR 0074, as ADR 0057 for guides): what a page looked like at one moment, its title and blocks, as
/// compressed JSON. A version never changes; restoring one makes a new state of the page. The kinds are a guide's.
/// </summary>
public sealed class PageVersion
{
    public const int NameMaxLength = GuideVersion.NameMaxLength;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid PageId { get; set; }

    /// <summary>1, 2, 3 and on within the page, in the order the versions were made.</summary>
    public int Number { get; set; }

    public GuideVersionKind Kind { get; set; }

    /// <summary>A person's name for the version; null for automatic ones.</summary>
    public string? Name { get; set; }

    /// <summary>Who saved it, or for an automatic version who made the last change in it; null once unknown.</summary>
    public Guid? AuthorId { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>The page's title then, for the list.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>How many blocks it had.</summary>
    public int BlockCount { get; set; }

    /// <summary>The page's title and blocks as gzip-compressed UTF-8 JSON.</summary>
    public byte[] Snapshot { get; set; } = [];

    /// <summary>SHA-256 of the uncompressed JSON: an automatic version equal to the last one is not made.</summary>
    public byte[] ContentHash { get; set; } = [];

    /// <summary>The number of the version a restore brought back (on the versions made before and by the restore).</summary>
    public int? RestoredNumber { get; set; }
}

/// <summary>
/// ADR 0074 with ADR 0027: a stored file (image, video or download) a page version shows. Versions share the page's
/// files rather than copying them; the storage clean-up keeps a file while a version lists it.
/// </summary>
public sealed class PageVersionFile
{
    public Guid VersionId { get; set; }

    public Guid PageId { get; set; }

    public string FileKey { get; set; } = string.Empty;
}

/// <summary>
/// EDT-12 for pages: a page that changed and gets an automatic version once it has been quiet until <see cref="DueUtc"/>,
/// which every change pushes back (as <see cref="GuideSnapshotSchedule"/> for guides).
/// </summary>
public sealed class PageSnapshotSchedule
{
    public Guid PageId { get; set; }

    public DateTime DueUtc { get; set; }

    /// <summary>Who made the last change, for the version's author.</summary>
    public Guid? LastEditorId { get; set; }
}
