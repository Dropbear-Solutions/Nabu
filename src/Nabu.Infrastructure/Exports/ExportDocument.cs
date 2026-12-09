using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// A guide as the exporters see it: what a reader of the guide sees, and nothing more. Every image is the flattened
/// rendition with blur, crop and highlight burnt in (PRV-02), written as a PNG file in <see cref="ImageFolder"/>.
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

    /// <summary>L10N-03: the language the guide is written in, as a culture name.</summary>
    public string Language { get; init; } = GuideLanguages.Default;

    /// <summary>BRD-02 (ADR 0061): the workspace's logo, colour and footer text, for the formats people read.</summary>
    public ExportBranding Branding { get; init; } = ExportBranding.None;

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
/// Each may be missing. Markdown and the Nabu guide file carry content to other tools and stay plain.
/// </summary>
public sealed record ExportBranding(string? WorkspaceName = null, ExportImage? Logo = null, string? Colour = null, string? Footer = null)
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
/// for a step without a screenshot.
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
