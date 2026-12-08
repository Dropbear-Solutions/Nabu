using System.Globalization;
using System.Text.RegularExpressions;

namespace Nabu.Core.Guides;

/// <summary>A point in the pixels of a step's original screenshot.</summary>
public sealed record ImagePoint(int X, int Y)
{
    public ImagePoint ClampTo(int width, int height) => new(Math.Clamp(X, 0, Math.Max(0, width - 1)), Math.Clamp(Y, 0, Math.Max(0, height - 1)));
}

/// <summary>IMG-04 to IMG-06 (ADR 0055): what an annotation is. Stored by name: never rename one.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<AnnotationKind>))]
public enum AnnotationKind
{
    /// <summary>IMG-04: a line from <see cref="Annotation.Points"/>[0] with an arrowhead at [1].</summary>
    Arrow,

    /// <summary>IMG-04: the outline of <see cref="Annotation.Box"/>.</summary>
    Rectangle,

    /// <summary>IMG-04: the ellipse inside <see cref="Annotation.Box"/>.</summary>
    Ellipse,

    /// <summary>IMG-04: a line between the two points.</summary>
    Line,

    /// <summary>IMG-04: a line through every point, as drawn.</summary>
    Freehand,

    /// <summary>IMG-05: <see cref="Annotation.Text"/> on a label whose top left corner is the box's.</summary>
    Text,

    /// <summary>IMG-05: <see cref="Annotation.Number"/> in a circle centred on the point.</summary>
    Badge,

    /// <summary>IMG-06: everything outside <see cref="Annotation.Box"/> dimmed.</summary>
    Spotlight,
}

/// <summary>IMG-04 (ADR 0055): how big strokes, text and badges are, relative to the screenshot. Stored by name.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<AnnotationSize>))]
public enum AnnotationSize
{
    Small,
    Medium,
    Large,
}

/// <summary>
/// IMG-04 to IMG-07 and A11Y-04 (ADR 0055): something drawn over a step's screenshot. Geometry is in the pixels of the
/// original screenshot, as for highlights and blurs. Only the fields of its <see cref="Kind"/> are kept; the rest are
/// dropped by <see cref="StepView.Normalize"/>.
/// </summary>
/// <param name="Id">Stable, so the editor can select, change and undo it.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Box">Rectangle, ellipse and spotlight: the area; text: where the label starts (its width wraps the text).</param>
/// <param name="Points">Arrow and line: two points; freehand: up to <see cref="Annotation.MaxPoints"/>; badge: its centre.</param>
/// <param name="Text">Text: up to <see cref="Annotation.MaxTextLength"/> characters, lines separated by <c>\n</c>.</param>
/// <param name="Number">Badge: 1 to <see cref="Annotation.MaxNumber"/>.</param>
/// <param name="Color">The colour, <c>#RRGGBB</c> (IMG-07: the editor offers the workspace's colours first).</param>
/// <param name="Size">How thick or large it is drawn.</param>
/// <param name="HighContrast">A11Y-04: drawn with a contrasting outline (and text on a solid label), to stand out on any screenshot.</param>
public sealed record Annotation(
    Guid Id,
    AnnotationKind Kind,
    ImageRect? Box = null,
    IReadOnlyList<ImagePoint>? Points = null,
    string? Text = null,
    int? Number = null,
    string Color = AnnotationStyle.DefaultColor,
    AnnotationSize Size = AnnotationSize.Medium,
    bool HighContrast = false)
{
    public const int MaxPoints = 500;
    public const int MaxTextLength = 200;
    public const int MaxTextLines = 5;
    public const int MaxNumber = 999;

    /// <summary>
    /// This annotation made valid for a <paramref name="width"/> × <paramref name="height"/> screenshot: geometry
    /// clamped to it, fields of other kinds dropped, text cleaned, colour and size checked. Null when nothing drawable
    /// is left (an empty box, a line of one point, no text…).
    /// </summary>
    public Annotation? Normalize(int width, int height)
    {
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Size))
        {
            return null;
        }

        var color = AnnotationStyle.IsColor(Color) ? Color.ToUpperInvariant() : AnnotationStyle.DefaultColor;
        var clean = new Annotation(Id == Guid.Empty ? Guid.NewGuid() : Id, Kind, Color: color, Size: Size, HighContrast: HighContrast);
        switch (Kind)
        {
            case AnnotationKind.Rectangle or AnnotationKind.Ellipse or AnnotationKind.Spotlight:
                return Box?.ClampTo(width, height) is { } box ? clean with { Box = box } : null;

            case AnnotationKind.Text:
                var text = CleanText(Text);
                var anchor = Box?.ClampTo(width, height);
                return text is null || anchor is null ? null : clean with { Box = anchor, Text = text };

            case AnnotationKind.Badge:
                return Number is >= 1 and <= MaxNumber && Points is [{ } centre, ..] ? clean with { Points = [centre.ClampTo(width, height)], Number = Number } : null;

            case AnnotationKind.Arrow or AnnotationKind.Line:
                if (Points is not [{ } from, { } to, ..])
                {
                    return null;
                }

                var ends = new[] { from.ClampTo(width, height), to.ClampTo(width, height) };
                return ends[0] == ends[1] ? null : clean with { Points = ends };

            case AnnotationKind.Freehand:
                var points = (Points ?? []).OfType<ImagePoint>().Take(MaxPoints).Select(p => p.ClampTo(width, height)).ToList();
                return points.Count >= 2 ? clean with { Points = points } : null;

            default:
                return null;
        }
    }

    /// <summary>Text as a label shows it: no control characters but line breaks, at most a few lines, trimmed; null if empty.</summary>
    public static string? CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n')
            .Select(line => new string([.. line.Select(c => char.IsControl(c) ? ' ' : c)]).TrimEnd())
            .Take(MaxTextLines);
        var joined = string.Join('\n', lines).Trim('\n', ' ');
        if (joined.Length == 0)
        {
            return null;
        }

        return joined.Length <= MaxTextLength ? joined : joined[..MaxTextLength].TrimEnd();
    }
}

/// <summary>
/// ADR 0055: how annotations look, in one place. The server's renderer draws with these numbers, and the editor
/// receives them with the guide (<c>annotationStyle</c>), so what an editor drew is what readers get. Lengths are in
/// pixels of the original screenshot and scale with it: <see cref="Unit"/> is the thickness of a medium stroke.
/// </summary>
public static partial class AnnotationStyle
{
    /// <summary>Orange 500, the highlight's colour: visible on light and dark interfaces.</summary>
    public const string DefaultColor = "#F97316";

    /// <summary>
    /// IMG-07: the colours the editor offers, after the workspace's own: orange (the highlight's), red, blue, green,
    /// purple, near-black and white.
    /// </summary>
    public static IReadOnlyList<string> Palette { get; } = [DefaultColor, "#DC2626", "#2563EB", "#16A34A", "#9333EA", "#111827", "#FFFFFF"];

    /// <summary>A11Y-04: the presets that stand out on any screenshot: black on yellow, and white on black.</summary>
    public static IReadOnlyList<string> HighContrastPalette { get; } = ["#FFD60A", "#000000"];

    /// <summary>Stroke thickness per size, in <see cref="Unit"/>s.</summary>
    public static IReadOnlyDictionary<AnnotationSize, double> StrokeScale { get; } = new Dictionary<AnnotationSize, double>
    {
        [AnnotationSize.Small] = 0.66,
        [AnnotationSize.Medium] = 1,
        [AnnotationSize.Large] = 1.6,
    };

    /// <summary>Text height per size, in <see cref="Unit"/>s.</summary>
    public static IReadOnlyDictionary<AnnotationSize, double> FontScale { get; } = new Dictionary<AnnotationSize, double>
    {
        [AnnotationSize.Small] = 4.5,
        [AnnotationSize.Medium] = 6,
        [AnnotationSize.Large] = 8,
    };

    /// <summary>Badge diameter per size, in <see cref="Unit"/>s.</summary>
    public static IReadOnlyDictionary<AnnotationSize, double> BadgeScale { get; } = new Dictionary<AnnotationSize, double>
    {
        [AnnotationSize.Small] = 7,
        [AnnotationSize.Medium] = 9,
        [AnnotationSize.Large] = 12,
    };

    /// <summary>An arrowhead's length and half its width, in strokes.</summary>
    public const double ArrowHeadLength = 4.5;

    public const double ArrowHeadHalfWidth = 2.5;

    /// <summary>Text labels: padding around the text and corner radius, in <see cref="Unit"/>s; line height in font sizes.</summary>
    public const double LabelPadding = 1.5;

    public const double LabelRadius = 1.2;

    public const double LineHeight = 1.25;

    /// <summary>How dark the area outside a spotlight gets (0 to 1).</summary>
    public const double SpotlightDim = 0.6;

    /// <summary>A11Y-04: the contrasting outline of a high-contrast annotation, in strokes, on each side.</summary>
    public const double HaloWidth = 0.6;

    /// <summary>The font of text labels and badges (ADR 0055: Inter, SIL Open Font License, served with Nabu).</summary>
    public const string FontFamily = "Inter";

    /// <summary>The thinnest a medium stroke is, in pixels.</summary>
    public const double UnitMinimum = 3;

    /// <summary>A medium stroke is the screenshot's shorter side divided by this, when that is more than <see cref="UnitMinimum"/>.</summary>
    public const double UnitDivisor = 300;

    /// <summary>The thickness of a medium stroke for a screenshot of this size: at least 3 pixels, more on larger images.</summary>
    public static double Unit(int imageWidth, int imageHeight) => Math.Max(UnitMinimum, Math.Min(imageWidth, imageHeight) / UnitDivisor);

    public static bool IsColor(string? value) => value is not null && ColorPattern().IsMatch(value);

    /// <summary>
    /// Text on this colour: white or near-black (#111827), whichever contrasts more with it (WCAG contrast ratio), so
    /// labels and badges stay readable on any colour a person picks.
    /// </summary>
    public static string TextOn(string color)
    {
        if (!IsColor(color))
        {
            return "#FFFFFF";
        }

        var background = Luminance(color);
        var onWhite = 1.05 / (background + 0.05);
        var onDark = (background + 0.05) / (Luminance("#111827") + 0.05);
        return onDark > onWhite ? "#111827" : "#FFFFFF";
    }

    /// <summary>WCAG relative luminance of a <c>#RRGGBB</c> colour.</summary>
    private static double Luminance(string color)
    {
        double Channel(int start)
        {
            var value = int.Parse(color.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }

    /// <summary>A11Y-04: the outline that sets this colour off: black around light colours, white around dark ones.</summary>
    public static string HaloOf(string color) => TextOn(color) == "#FFFFFF" ? "#FFFFFF" : "#000000";

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorPattern();
}
