namespace Nabu.Core.Guides;

/// <summary>EXP-01, EXP-02, EXP-09, and EXP-03 and EXP-04 (ADR 0061). Stored as numbers: never renumber.</summary>
public enum ExportFormat
{
    Pdf = 0,
    Markdown = 1,
    Native = 2,

    /// <summary>EXP-03 (ADR 0061): one HTML file that holds its images, readable offline in any browser.</summary>
    Html = 3,

    /// <summary>EXP-04 (ADR 0061): a Word document (.docx).</summary>
    Word = 4,
}

public enum ExportStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
}

/// <summary>
/// An export requested by one person. The file is built by a job, stored as a blob and expires. ADR 0074: the export
/// of a page has <see cref="PageId"/> and no <see cref="GuideId"/>.
/// </summary>
public sealed class ExportFile
{
    public const int FileNameMaxLength = 200;

    public const int FailureReasonMaxLength = 300;

    /// <summary>Exported files are deleted after a day.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid? GuideId { get; set; }

    /// <summary>ADR 0074: the page exported, for the export of a page.</summary>
    public Guid? PageId { get; set; }

    /// <summary>The guide or page exported.</summary>
    public Nabu.Core.Permissions.ItemRef Item => PageId is { } page
        ? Nabu.Core.Permissions.ItemRef.Page(page)
        : Nabu.Core.Permissions.ItemRef.Guide(GuideId ?? Guid.Empty);

    public Guid RequestedByUserId { get; set; }

    public ExportFormat Format { get; set; }

    public ExportStatus Status { get; set; } = ExportStatus.Queued;

    /// <summary>How far the job has got, from 0 to 100.</summary>
    public int Progress { get; set; }

    /// <summary>Why the export failed, in words the person who asked for it can act on.</summary>
    public string? FailureReason { get; set; }

    public string? BlobKey { get; set; }

    public string? FileName { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime? CompletedUtc { get; set; }

    public DateTime? ExpiresUtc { get; set; }

    /// <summary>
    /// WP-1.1, SEC-15: for the export of a page, the guides whose steps went into the file (those the requester could
    /// read when it was made), as <see cref="EmbeddedGuides"/> joins them. The file is served only while the requester
    /// can still read every one of them, as it is only while they can read the page.
    /// </summary>
    public string? EmbeddedGuideIds { get; set; }

    /// <summary>Joins guide IDs for <see cref="EmbeddedGuideIds"/>: null for none.</summary>
    public static string? JoinGuideIds(IEnumerable<Guid> guideIds)
    {
        ArgumentNullException.ThrowIfNull(guideIds);
        var ids = guideIds.Distinct().Select(id => id.ToString("D")).ToList();
        return ids.Count == 0 ? null : string.Join(',', ids);
    }

    /// <summary>The guide IDs <see cref="JoinGuideIds"/> joined; what is not an ID is left out.</summary>
    public static IReadOnlyList<Guid> SplitGuideIds(string? joined) =>
        string.IsNullOrEmpty(joined)
            ? []
            : [.. joined.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(part => Guid.TryParse(part, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct()];

    /// <summary>The guides whose steps an export of a page holds (<see cref="EmbeddedGuideIds"/>).</summary>
    public IReadOnlyList<Guid> EmbeddedGuides => SplitGuideIds(EmbeddedGuideIds);
}
