using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// A guide as the exporters see it: what a reader of the guide sees, and nothing more. Every image is the flattened
/// rendition with blur, crop and highlight burnt in (PRV-02), written as a PNG file in <see cref="ImageFolder"/>.
/// ADR 0074: a page is exported as one too (<see cref="Type"/>, and <see cref="GuideId"/> is the page's): its own
/// blocks are rows without a number, and each guide on it is a heading followed by its rows, numbered from 1.
/// </summary>
public sealed record ExportDocument(
    Guid GuideId,
    string Title,
    string DescriptionHtml,
    string DescriptionText,
    string OwnerName,
    string? SourceDomain,
    GuideStatus Status,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    DateTime ExportedUtc,
    string ImageFolder,
    IReadOnlyList<ExportStep> Steps)
{
    /// <summary>The number of steps; section headings are not steps (GEN-06).</summary>
    public int StepCount => Steps.Count(s => s.Kind == StepKind.Step);

    /// <summary>GEN-06: whether the guide has section headings.</summary>
    public bool HasSections => Steps.Any(s => s.Kind == StepKind.Section);

    /// <summary>GEN-06 and EDT-07: whether the guide has rows that are not steps (headings or callouts).</summary>
    public bool HasOtherRows => Steps.Any(s => s.Kind != StepKind.Step);

    /// <summary>
    /// PAG-04 (ADR 0074): a page's table of contents, as its viewer has it: its headings and the title of each guide on
    /// it that the requester reads, in order (the rows with an <see cref="ExportStep.Anchor"/>). The formats show it at
    /// the start when it has two entries or more, as the viewer does. Empty for a guide.
    /// </summary>
    public IReadOnlyList<ExportStep> Contents => [.. Steps.Where(s => s.Kind == StepKind.Section && s.Anchor is not null)];

    /// <summary>PAG-04: whether the formats show <see cref="Contents"/>: as in the viewer, from two entries.</summary>
    public bool HasContents => Contents.Count > 1;

    /// <summary>ADR 0074: whether this is a guide or a page.</summary>
    public Nabu.Core.Permissions.ItemType Type { get; init; } = Nabu.Core.Permissions.ItemType.Guide;

    /// <summary>L10N-03: the language the guide is written in, as a culture name.</summary>
    public string Language { get; init; } = GuideLanguages.Default;

    /// <summary>BRD-02 (ADR 0061): the workspace's logo, colour and footer text, for the formats people read.</summary>
    public ExportBranding Branding { get; init; } = ExportBranding.None;

    /// <summary>
    /// WP-1.1, SEC-15: for a page, the guides whose steps it holds (those the requester could read). The file is served
    /// only while the requester can still read each of them (<see cref="Nabu.Core.Guides.ExportFile.EmbeddedGuideIds"/>).
    /// </summary>
    public IReadOnlyList<Guid> EmbeddedGuides { get; init; } = [];

    /// <summary>
    /// L10N-06 (ADR 0080): the time zone (an IANA id) of the person the document is for, in which its dates are
    /// written, in the current culture; UTC when null.
    /// </summary>
    public string? TimeZone { get; init; }

    /// <summary>The full path of a step's image file.</summary>
    public string ImagePath(ExportImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Path.Combine(ImageFolder, image.FileName);
    }
}

/// <summary>
/// BRD-02 (ADR 0061): how a workspace brands the exports people read (PDF, Word and HTML): its logo, a PNG written in
/// the export's image folder as <see cref="LogoFileName"/>; its colour (<c>#rrggbb</c>); and a line of footer text.
/// Each may be missing. Markdown and the Nabu guide file carry content to other tools and stay plain. BRD-04 (ADR 0080):
/// <see cref="Credit"/> says "Made with Nabu" at their foot, unless the workspace turned it off as for shared guides.
/// </summary>
public sealed record ExportBranding(string? WorkspaceName = null, ExportImage? Logo = null, string? Colour = null, string? Footer = null, bool Credit = false)
{
    public const string LogoFileName = "logo.png";

    public static ExportBranding None { get; } = new();

    /// <summary>Whether exports in <paramref name="format"/> are branded: the documents people read, not Markdown or the guide file.</summary>
    public static bool AppliesTo(ExportFormat format) => format is ExportFormat.Pdf or ExportFormat.Html or ExportFormat.Word;

    /// <summary>The colour of the rule under the title and behind step numbers: the workspace's, or Nabu's blue.</summary>
    public string Accent => Nabu.Core.Workspaces.Branding.NormaliseColour(Colour, out var valid) is { } colour && valid
        ? colour
        : Nabu.Core.Workspaces.Branding.DefaultColour;

    /// <summary>The colour of step numbers on that accent: white or black, whichever reads better.</summary>
    public string OnAccent => Nabu.Core.Workspaces.Branding.TextOn(Accent);

    /// <summary>The accent made dark enough to be text on white (4.5:1), for formats where numbers are coloured text.</summary>
    public string AccentText => Nabu.Core.Workspaces.Branding.ReadableOnWhite(Accent);
}

/// <summary>
/// One row of an exported guide: a step, a section heading (GEN-06, <see cref="Kind"/>) whose title is its
/// <see cref="InstructionText"/>, or a callout (EDT-07) of <see cref="CalloutStyle"/>. Only steps have a
/// <see cref="Number"/> (1, 2, 3 and on, straight through the sections) and maybe an <see cref="Image"/>; it is null
/// for a step without a screenshot. ADR 0074: in a page's export, a step without a number is a block of the page
/// itself (its rich text, or an image described by <see cref="InstructionText"/>), shown as it is.
/// </summary>
public sealed record ExportStep(
    Guid Id,
    int? Number,
    StepActionType ActionType,
    string InstructionHtml,
    string InstructionText,
    string? PageUrl,
    string? PageTitle,
    string? TypedValue,
    ExportImage? Image,
    StepKind Kind = StepKind.Step,
    CalloutStyle? CalloutStyle = null)
{
    /// <summary>EDT-11 (ADR 0077): the guide and row this one was copied from, by id only; null when it was not copied.</summary>
    public StepSource? CopiedFrom { get; init; }

    /// <summary>ADR 0074: how deep a section heading is: 1 under the title, 2 under that (a page's smaller headings).</summary>
    public int Level { get; init; } = 1;

    /// <summary>ADR 0074: which guide of a page a numbered step belongs to (from 1); 0 in a guide's own export.</summary>
    public int Group { get; init; }

    /// <summary>
    /// PAG-04 (ADR 0074): for a heading of a page or the title of a guide on it, the id its table of contents links to,
    /// the viewer's (<c>h-{blockId}</c>, <c>g1-guide-title</c>); null for every other row.
    /// </summary>
    public string? Anchor { get; init; }

    /// <summary>Whether this is a block of a page shown as it is: rich text or an image, without a number (ADR 0074).</summary>
    public bool IsContent => Kind == StepKind.Step && Number is null;
}

/// <summary>
/// A step's flattened image, stored as <c>images/{FileName}</c> in the zip exports: a PNG, or for PDF and HTML the
/// lossless WebP the image is stored as (ADR 0061).
/// </summary>
public sealed record ExportImage(string FileName, int Width, int Height)
{
    public const string PngContentType = "image/png";

    public const string Folder = "images";

    public const string WebPExtension = "webp";

    /// <summary>The image's media type, from its file name: <c>image/png</c> or <c>image/webp</c>.</summary>
    public string ContentType => FileName.EndsWith("." + WebPExtension, StringComparison.OrdinalIgnoreCase) ? "image/webp" : PngContentType;

    /// <summary>The image's path inside a zip export, with forward slashes.</summary>
    public string RelativePath => Folder + "/" + FileName;

    /// <summary>The file name of step <paramref name="number"/>'s image: <c>step-001.png</c>.</summary>
    public static string FileNameFor(int number, string extension = "png") =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"step-{number:000}.{extension}");
}
