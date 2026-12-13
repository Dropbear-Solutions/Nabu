namespace Nabu.Core.Guides;

/// <summary>EDT-12 (ADR 0057): why a version was made. Stored as numbers: never renumber.</summary>
public enum GuideVersionKind
{
    /// <summary>Made by Nabu once an editing session had been quiet for a while.</summary>
    Automatic = 0,

    /// <summary>Saved by a person, with a name.</summary>
    Named = 1,

    /// <summary>
    /// The guide as it was published, with what was blurred drawn into its screenshots. EDT-12 (ADR 0057): made when a
    /// guide in a folder without approvals is published. COL-04 (ADR 0058): made when a folder started to require
    /// approvals, so a guide readers could already see stays as they saw it.
    /// </summary>
    Published = 2,

    /// <summary>
    /// The guide as it was just before an older version was restored, when no version had it yet, so the restore can
    /// itself be undone.
    /// </summary>
    BeforeRestore = 3,

    /// <summary>The guide as a restore made it: the older version <see cref="GuideVersion.RestoredNumber"/> brought back.</summary>
    Restored = 4,

    /// <summary>
    /// COL-04 (ADR 0058): the guide as it was sent for review, with what was blurred drawn into its screenshots, so
    /// what the reviewers approve is exactly what readers get once it is published.
    /// </summary>
    Review = 5,

    /// <summary>
    /// AI-02 to AI-05 (ADR 0062): the guide as it was just before the first suggestion of a request was accepted, so
    /// what the AI changed can be compared and undone.
    /// </summary>
    BeforeAiChange = 6,
}

/// <summary>
/// EDT-12 (ADR 0057): what a guide looked like at one moment: its title, description and rows with their layers, as a
/// compressed <see cref="GuideSnapshot"/>. A version never changes; restoring one makes a new state of the guide.
/// </summary>
public sealed class GuideVersion
{
    public const int NameMaxLength = 200;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid GuideId { get; set; }

    /// <summary>1, 2, 3 and on within the guide, in the order the versions were made.</summary>
    public int Number { get; set; }

    public GuideVersionKind Kind { get; set; }

    /// <summary>A person's name for the version; null for automatic ones.</summary>
    public string? Name { get; set; }

    /// <summary>Who saved it, or for an automatic version who made the last change in it; null once unknown.</summary>
    public Guid? AuthorId { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>The guide's title then, for the list.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>How many steps it had (headings and callouts are not steps).</summary>
    public int StepCount { get; set; }

    /// <summary>The <see cref="GuideSnapshot"/> as gzip-compressed UTF-8 JSON (<see cref="GuideSnapshots"/>).</summary>
    public byte[] Snapshot { get; set; } = [];

    /// <summary>SHA-256 of the uncompressed JSON: an automatic version equal to the last one is not made.</summary>
    public byte[] ContentHash { get; set; } = [];

    /// <summary>The number of the version a restore brought back (on the versions made before and by the restore).</summary>
    public int? RestoredNumber { get; set; }
}

/// <summary>
/// ADR 0057 with ADR 0027 and ADR 0028: an image a version shows. The storage clean-up keeps the file while a version
/// keeps it, and the media endpoint serves renditions of it to the guide's editors.
/// </summary>
public sealed class GuideVersionImage
{
    public Guid VersionId { get; set; }

    public Guid GuideId { get; set; }

    public string BlobKey { get; set; } = string.Empty;

    /// <summary><see cref="ImageSource.Hash"/> of the image with its layers in the version.</summary>
    public byte[] SourceHash { get; set; } = [];

    /// <summary>
    /// False for a screenshot whose blurs were still in review (PRV-07): a version does not keep it alive past the
    /// review, so the workspace's originals policy decides what becomes of it, as for any other. False too once
    /// <see cref="Redacted"/>.
    /// </summary>
    public bool KeepsBlob { get; set; }

    /// <summary>
    /// PRV-07 (ADR 0043 and 0057): true once a step of the guide had blurs flattened into this screenshot. It is then an
    /// original: the version no longer shows it (not even blurred as it was), nor brings it back on a restore, and the
    /// workspace's originals policy alone decides whether the file is kept.
    /// </summary>
    public bool Redacted { get; set; }
}

/// <summary>
/// EDT-12 (ADR 0057): a guide that changed and gets an automatic version once it has been quiet until
/// <see cref="DueUtc"/>, which every change pushes back. Kept apart from the guide's row, so this bookkeeping never
/// changes the guide's row version under an open editor.
/// </summary>
public sealed class GuideSnapshotSchedule
{
    public Guid GuideId { get; set; }

    public DateTime DueUtc { get; set; }

    /// <summary>Who made the last change, for the version's author.</summary>
    public Guid? LastEditorId { get; set; }
}

