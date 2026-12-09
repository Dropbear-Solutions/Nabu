namespace Nabu.Core.Pages;

/// <summary>PAG-01 (ADR 0059): what a block of a page is. Stored as numbers: never renumber.</summary>
public enum PageBlockKind
{
    /// <summary>A heading (level 2 or 3); the table of contents is made of them (PAG-04).</summary>
    Heading = 0,

    /// <summary>Rich text between guides, stored sanitised (SEC-14).</summary>
    Text = 1,

    /// <summary>PAG-03: a guide, shown live: as each reader reads it now.</summary>
    Guide = 2,

    /// <summary>PAG-02: a video from YouTube or Vimeo, or an uploaded MP4 file.</summary>
    Video = 3,

    /// <summary>PAG-02: an uploaded image, re-encoded like screenshots.</summary>
    Image = 4,

    /// <summary>PAG-02: an uploaded file, offered for download.</summary>
    File = 5,

    /// <summary>PAG-01 (ADR 0074): a note readers should not miss (tip, note, warning or danger), as guides have (EDT-07).</summary>
    Callout = 6,

    /// <summary>PAG-01 (ADR 0074): a line between two parts of the page.</summary>
    Divider = 7,
}

/// <summary>PAG-02: where a video block's video is. Stored as numbers: never renumber.</summary>
public enum VideoProvider
{
    /// <summary>A file uploaded to Nabu.</summary>
    Upload = 0,
    YouTube = 1,
    Vimeo = 2,
}

/// <summary>
/// PAG-01 (ADR 0059): a page that combines guides with rich text, headings, videos, images and files. It lives in a
/// folder of the library, and people can see and change it as they can the folder's guides (ADR 0025).
/// </summary>
public sealed class Page
{
    public const int TitleMaxLength = 200;

    /// <summary>A page has at most this many blocks.</summary>
    public const int MaxBlocks = 200;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public Guid FolderId { get; set; }

    public Guid OwnerId { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>L10N-03: the language the page is written in (see <see cref="Nabu.Core.Guides.Guide.Language"/>).</summary>
    public string Language { get; set; } = Nabu.Core.Guides.GuideLanguages.Default;

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>
    /// EDT-12 and COL-04 for pages (ADR 0074): Draft, Published, In review or Archived, as a guide's. Outside folders that
    /// require approvals it is a label; in them, Published and In review are set by reviews only.
    /// </summary>
    public Nabu.Core.Guides.GuideStatus Status { get; set; }

    /// <summary>COL-04 (ADR 0074): in a folder that requires approvals, the version its readers get; null while none was approved.</summary>
    public int? PublishedVersionNumber { get; set; }

    /// <summary>When the page was last published.</summary>
    public DateTime? PublishedUtc { get; set; }

    /// <summary>LIB-08: in the trash since then.</summary>
    public DateTime? DeletedUtc { get; set; }

    /// <summary>LIB-08: the trash entry it was deleted with (on its own or with a folder).</summary>
    public Guid? TrashEntryId { get; set; }

    public byte[] RowVersion { get; set; } = [];
}

/// <summary>PAG-01: one block of a page. Only the fields of its <see cref="Kind"/> are set.</summary>
public sealed class PageBlock
{
    public const int TextMaxLength = 20_000;
    public const int HeadingMaxLength = 200;
    public const int CaptionMaxLength = 500;
    public const int FileNameMaxLength = 255;
    public const int ContentTypeMaxLength = 100;
    public const int VideoIdMaxLength = 32;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid PageId { get; set; }

    public int SortOrder { get; set; }

    public PageBlockKind Kind { get; set; }

    /// <summary>A text or callout block's rich text, sanitised.</summary>
    public string Html { get; set; } = string.Empty;

    /// <summary>A heading's title; a text or callout block's plain text; an image's alternative text; a video's or file's caption.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>A heading's level: 2 or 3 (the page's title is 1).</summary>
    public int? Level { get; set; }

    /// <summary>A guide block's guide.</summary>
    public Guid? GuideId { get; set; }

    /// <summary>
    /// PAG-03 (ADR 0074): the version of the guide a guide block is pinned to; null shows the guide live, as each reader
    /// may read it now.
    /// </summary>
    public int? GuideVersionNumber { get; set; }

    /// <summary>PAG-01: a callout's look (tip, note, warning or danger), as a guide's callouts (EDT-07).</summary>
    public Nabu.Core.Guides.CalloutStyle? CalloutStyle { get; set; }

    public VideoProvider? VideoProvider { get; set; }

    /// <summary>The YouTube or Vimeo video's ID (never a whole address: only these two players are embedded).</summary>
    public string? VideoId { get; set; }

    /// <summary>An uploaded image's, file's or video's content key (ADR 0027).</summary>
    public string? FileKey { get; set; }

    /// <summary>An uploaded file's name, as the person who uploaded it named it (cleaned).</summary>
    public string? FileName { get; set; }

    public string? ContentType { get; set; }

    public long? FileSize { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    /// <summary>
    /// GEN-07 (ADR 0074): what an image block's image looks like, as <see cref="Nabu.Core.Guides.Step.ImageSourceHash"/>
    /// is for a step: the hash of <see cref="FileKey"/> with no layers, computed by the database
    /// (<see cref="ImageSourceSql"/>), so its renditions are kept while the block shows it. Null for other blocks.
    /// </summary>
    public byte[]? ImageSourceHash { get; private set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    public byte[] RowVersion { get; set; } = [];

    /// <summary>
    /// The SQL that computes <see cref="ImageSourceHash"/>: <see cref="Nabu.Core.Guides.ImageSource.Hash"/> of the
    /// image's key and no view, for an image block (kind 4) with a file; a test keeps the two equal.
    /// </summary>
    public const string ImageSourceSql =
        "CASE WHEN [Kind] = 4 AND [FileKey] IS NOT NULL THEN CAST(HASHBYTES('SHA2_256', [FileKey] + NCHAR(10)) AS binary(32)) END";
}
