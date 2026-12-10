namespace Nabu.Core.Guides;

/// <summary>LIB-10: where a guide is in its life. Stored as numbers: never renumber.</summary>
public enum GuideStatus
{
    Draft = 0,
    Published = 1,

    /// <summary>Waiting for someone to check it; with an approval policy, while a review is open (COL-04).</summary>
    InReview = 2,

    /// <summary>Kept for reference; left out of the library unless asked for.</summary>
    Archived = 3,
}

/// <summary>
/// A step-by-step guide (GEN-01). It belongs to exactly one workspace and is private to its owner until it is shared
/// (ADR 0003). Rich text is stored sanitised (SEC-14), with a plain-text copy for search (LIB-02) and Markdown.
/// </summary>
public sealed class Guide
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 20_000;
    public const int SourceDomainMaxLength = 253;

    /// <summary>The longest <see cref="SourceApp"/>: an app's display name as the desktop recorder sends it.</summary>
    public const int SourceAppMaxLength = 200;

    /// <summary>A guide has at most this many steps, so one guide can always be loaded and exported in one go.</summary>
    public const int MaxSteps = 500;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public Guid OwnerId { get; set; }

    /// <summary>LIB-03: the folder the guide is in: a shared folder, or its owner's personal space (ADR 0025).</summary>
    public Guid FolderId { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>EDT-04: sanitised HTML.</summary>
    public string DescriptionHtml { get; set; } = string.Empty;

    /// <summary>Plain text of <see cref="DescriptionHtml"/>, for search.</summary>
    public string DescriptionText { get; set; } = string.Empty;

    /// <summary>
    /// L10N-03: the language the guide is written in, as a BCP 47 culture name (<c>en-GB</c>, <c>de-DE</c>): the profile
    /// language of the person who recorded or created it. Generated step text and AI suggestions (AI-02 to AI-06) are
    /// written in it. Guides from before v1.0 are <c>en</c>.
    /// </summary>
    public string Language { get; set; } = GuideLanguages.Default;

    /// <summary>The site the guide was recorded on, e.g. <c>app.example.com</c>; null for a manual guide.</summary>
    public string? SourceDomain { get; set; }

    /// <summary>
    /// LIB-05, DSK-01: the desktop app a guide was recorded in, e.g. <c>Notepad</c> (the display name of the first app
    /// a step was taken in, which its title names); null for a guide recorded in a browser or made by hand.
    /// </summary>
    public string? SourceApp { get; set; }

    public GuideStatus Status { get; set; } = GuideStatus.Draft;

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>
    /// LIB-08: in the trash since then. A deleted guide is invisible everywhere except the trash, including its images
    /// and exports, until it is restored or purged (ADR 0031).
    /// </summary>
    public DateTime? DeletedUtc { get; set; }

    /// <summary>LIB-08: the trash entry it was deleted with (on its own or with a folder), restored and purged with it.</summary>
    public Guid? TrashEntryId { get; set; }

    /// <summary>
    /// COL-04 (ADR 0058): in a folder that requires approvals, the version people who cannot edit the guide see (its
    /// readers, share links, their exports); null while none has been approved. Ignored outside such folders.
    /// </summary>
    public int? PublishedVersionNumber { get; set; }

    /// <summary>COL-04: when <see cref="PublishedVersionNumber"/> was published.</summary>
    public DateTime? PublishedUtc { get; set; }

    /// <summary>EDT-05: optimistic concurrency for the guide's own fields.</summary>
    public byte[] RowVersion { get; set; } = [];

    public List<Step> Steps { get; } = [];
}

/// <summary>L10N-03: the language of a guide or page.</summary>
public static class GuideLanguages
{
    /// <summary>English, for guides and pages made before languages were stored, and when nothing else is known.</summary>
    public const string Default = "en";

    public const int MaxLength = 35;

    /// <summary>
    /// The culture name to store for <paramref name="name"/> (as the runtime spells it), or null when it is not a
    /// culture the runtime knows. Neutral languages (<c>de</c>) and specific ones (<c>de-AT</c>) are both accepted.
    /// </summary>
    public static string? Normalize(string? name)
    {
        var value = name?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return null;
        }

        try
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(value, predefinedOnly: true);
            return culture.Equals(System.Globalization.CultureInfo.InvariantCulture) ? null : culture.Name;
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The language for a guide made by someone whose profile language is <paramref name="culture"/>.</summary>
    public static string For(string? culture) => Normalize(culture) ?? Default;
}
