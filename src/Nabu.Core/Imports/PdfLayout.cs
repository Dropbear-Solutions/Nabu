using System.Globalization;
using System.Text.RegularExpressions;

namespace Nabu.Core.Imports;

/// <summary>
/// EXP-10: a word on a page of a PDF, with its box measured from the page's top-left corner (y grows downwards), the
/// size of its font, and the address of the link it is in, if any.
/// </summary>
public sealed record LayoutWord(string Text, double Left, double Top, double Right, double Bottom, double FontSize, string? Href = null)
{
    public double Height => Bottom - Top;

    public double Middle => (Top + Bottom) / 2;
}

/// <summary>EXP-10: a picture drawn on a page of a PDF, with its box measured like <see cref="LayoutWord"/>'s.</summary>
public sealed record LayoutImage(double Left, double Top, double Right, double Bottom, byte[]? Data)
{
    public double Width => Right - Left;
}

/// <summary>EXP-10: a page of a PDF: its size, its words and its pictures.</summary>
public sealed record LayoutPage(double Width, double Height, IReadOnlyList<LayoutWord> Words, IReadOnlyList<LayoutImage> Images);

/// <summary>
/// EXP-10 (ADR 0090): reads the blocks of a guide from where its words and pictures are on the pages of a PDF, as Scribe
/// lays out its PDF exports: the title in the largest type at the top of the first page, the description under it,
/// then each step as its number with its text beside it and its screenshot below, and a page number at the foot of
/// each page. The words are put in lines, the lines in paragraphs, and a line that starts with the next step's number
/// starts that step; it works from positions and sizes alone, so neither fonts nor colours matter.
/// </summary>
public static partial class PdfLayout
{
    /// <summary>A heading's type is at least this much larger than the steps' text.</summary>
    private const double HeadingScale = 1.2;

    /// <summary>The share of a page's height at its top and foot where a lone page number is a header or footer.</summary>
    private const double MarginShare = 0.1;

    /// <summary>The blocks of the pages, in reading order, for <see cref="ImportedGuide.Assemble"/>.</summary>
    public static IReadOnlyList<ImportBlock> Blocks(IEnumerable<LayoutPage> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var items = new List<Item>();
        foreach (var page in pages)
        {
            var lines = Lines(page.Words.Where(w => !string.IsNullOrWhiteSpace(w.Text)))
                .Where(line => !IsPageFurniture(line, page))
                .Select(line => new Item(line.Top, line.Left, line, null));
            var images = page.Images.Where(i => i.Width > 0 && i.Bottom > i.Top).Select(i => new Item(i.Top, i.Left, null, i));
            items.AddRange(lines.Concat(images).OrderBy(i => i.Top).ThenBy(i => i.Left));
            items.Add(Item.PageBreak);
        }

        var parts = Parts(items);
        return Classify(parts);
    }

    /// <summary>Words whose middles are level, left to right, as lines from the top of the page down.</summary>
    internal static List<Line> Lines(IEnumerable<LayoutWord> words)
    {
        var lines = new List<Line>();
        foreach (var word in words.OrderBy(w => w.Middle).ThenBy(w => w.Left))
        {
            // A word belongs to a line when its middle is within half a line's height of the line's middle: the step
            // number, in larger type, and the step's text sit on one line.
            var line = lines.LastOrDefault(l => Math.Abs(l.Middle - word.Middle) <= Math.Max(l.Height, word.Height) / 2);
            if (line is null)
            {
                lines.Add(new Line([word]));
            }
            else
            {
                line.Words.Add(word);
            }
        }

        foreach (var line in lines)
        {
            line.Words.Sort((a, b) => a.Left.CompareTo(b.Left));
        }

        return [.. lines.OrderBy(l => l.Top)];
    }

    /// <summary>A page number (or "Page 2 of 9") in the top or bottom margin, or Scribe's "Made with Scribe" line.</summary>
    private static bool IsPageFurniture(Line line, LayoutPage page)
    {
        var text = line.Text;
        if (BrandingPattern().IsMatch(text))
        {
            return true;
        }

        var inMargin = line.Bottom <= page.Height * MarginShare || line.Top >= page.Height * (1 - MarginShare);
        return inMargin && PageNumberPattern().IsMatch(text);
    }

    /// <summary>
    /// The lines and pictures as parts: a numbered step (the next number at the start of a line), a paragraph of other
    /// text (lines of one size close under each other, starting where the first did), or a picture.
    /// </summary>
    private static List<Part> Parts(List<Item> items)
    {
        var parts = new List<Part>();
        var expected = 1;
        Part? open = null;
        Line? previous = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Image is { } image)
            {
                parts.Add(new Part(PartKind.Image, image.Left, 0) { Image = image });

                // A paragraph does not run on past a picture below it; a logo beside a title that wraps does not end it.
                if (previous is null || image.Top >= previous.Bottom)
                {
                    open = null;
                    previous = null;
                }

                continue;
            }

            if (item == Item.PageBreak)
            {
                // Nor onto the next page.
                open = null;
                previous = null;
                continue;
            }

            var line = item.Line!;
            if (StepNumber(line, expected, NextLine(items, i)) is { } text)
            {
                open = new Part(PartKind.Step, text.Count > 0 ? text[0].Left : line.Words[0].Right, text.Count > 0 ? Size(text) : 0);
                open.Words.AddRange(text);
                parts.Add(open);
                expected++;
            }
            else if (open is not null && previous is not null && Continues(open, previous, line))
            {
                open.Words.AddRange(line.Words);
                if (open.FontSize == 0)
                {
                    open.FontSize = line.FontSize;
                }
            }
            else
            {
                open = new Part(PartKind.Text, line.Left, line.FontSize);
                open.Words.AddRange(line.Words);
                parts.Add(open);
            }

            previous = line;
        }

        return parts;
    }

    /// <summary>
    /// The words of a step's text when <paramref name="line"/> starts with the number <paramref name="expected"/>
    /// ("3" or "3."), alone or before the text; null when it does not. A number alone on its line is a step's only
    /// when the next line starts to the right of it, as its text.
    /// </summary>
    private static List<LayoutWord>? StepNumber(Line line, int expected, Line? next)
    {
        var first = line.Words[0];
        var number = StepNumberPattern().Match(first.Text.Trim());
        if (!number.Success || number.Groups[1].Value != expected.ToString(CultureInfo.InvariantCulture))
        {
            return null;
        }

        var rest = line.Words.Skip(1).ToList();
        if (rest.Count > 0)
        {
            return rest[0].Left > first.Right ? rest : null;
        }

        return next is not null && next.Left > first.Right && next.Top - line.Bottom <= Math.Max(line.Height, next.Height) * 2 ? rest : null;
    }

    private static Line? NextLine(List<Item> items, int index) =>
        index + 1 < items.Count && items[index + 1].Line is { } next ? next : null;

    /// <summary>Whether <paramref name="line"/> carries on the paragraph or step text above it.</summary>
    private static bool Continues(Part open, Line previous, Line line)
    {
        var size = open.FontSize == 0 ? line.FontSize : open.FontSize;
        var sameSize = Math.Abs(line.FontSize - size) <= Math.Max(0.5, size * 0.1);
        var close = line.Top - previous.Bottom <= Math.Max(previous.Height, line.Height);
        var aligned = line.Left >= open.Left - Math.Max(3, size * 0.3);
        return sameSize && close && aligned;
    }

    /// <summary>
    /// The parts as blocks. Before the first step, the text in the largest type is the title, when it is larger than
    /// the rest or alone, and the rest is the description; after it, text in type clearly larger than the steps' is a
    /// section heading, and the rest a callout.
    /// </summary>
    private static List<ImportBlock> Classify(List<Part> parts)
    {
        var firstStep = parts.FindIndex(p => p.Kind == PartKind.Step);
        var stepSize = parts.Where(p => p.Kind == PartKind.Step && p.FontSize > 0).Select(p => p.FontSize).DefaultIfEmpty(0).Min();
        var before = (firstStep < 0 ? parts : parts.Take(firstStep)).Where(p => p.Kind == PartKind.Text).ToList();
        var titleSize = before.Select(p => p.FontSize).DefaultIfEmpty(0).Max();
        var hasTitle = before.Count == 1 || (before.Count > 1 && titleSize > before.Min(p => p.FontSize) + 0.5);
        var blocks = new List<ImportBlock>();
        var titled = false;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Kind == PartKind.Image)
            {
                blocks.Add(ImportBlock.Picture(new ImportedImage(part.Image!.Data, part.Image.Width)));
                continue;
            }

            var beforeSteps = firstStep < 0 || i < firstStep;
            var kind = part.Kind switch
            {
                PartKind.Step => ImportBlockKind.Step,
                _ when beforeSteps && hasTitle && !titled && part.FontSize >= titleSize => ImportBlockKind.Heading,
                _ when !beforeSteps && stepSize > 0 && part.FontSize >= stepSize * HeadingScale => ImportBlockKind.Heading,
                _ => ImportBlockKind.Text,
            };

            titled |= beforeSteps && kind == ImportBlockKind.Heading;
            blocks.Add(ImportBlock.Of(kind, part.Paragraph()));
        }

        return blocks;
    }

    private static double Size(IEnumerable<LayoutWord> words)
    {
        var sizes = words.Select(w => w.FontSize > 0 ? w.FontSize : w.Height).Order().ToList();
        return sizes.Count == 0 ? 0 : sizes[sizes.Count / 2];
    }

    /// <summary>A step's number at the start of its line: "7", "7." or "7)".</summary>
    [GeneratedRegex(@"^(\d{1,3})[.)]?$", RegexOptions.CultureInvariant)]
    private static partial Regex StepNumberPattern();

    /// <summary>"7", "- 7 -", "Page 7", "7 of 9" or "7 / 9".</summary>
    [GeneratedRegex(@"^(?:page\s+)?[-–—\s]*\d{1,4}[-–—\s]*(?:(?:of|/)\s*\d{1,4})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageNumberPattern();

    [GeneratedRegex(@"^(?:made|created|powered)\s+(?:with|by|using)\s+scribe\b|scribehow\.com", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrandingPattern();

    internal sealed class Line(List<LayoutWord> words)
    {
        public List<LayoutWord> Words { get; } = words;

        public double Top => Words.Min(w => w.Top);

        public double Bottom => Words.Max(w => w.Bottom);

        public double Height => Bottom - Top;

        public double Middle => (Top + Bottom) / 2;

        public double Left => Words[0].Left;

        public double FontSize => Size(Words);

        public string Text => string.Join(' ', Words.Select(w => w.Text.Trim()));
    }

    private sealed record Item(double Top, double Left, Line? Line, LayoutImage? Image)
    {
        public static readonly Item PageBreak = new(double.MaxValue, 0, null, null);
    }

    private enum PartKind
    {
        Step,
        Text,
        Image,
    }

    private sealed class Part(PartKind kind, double left, double fontSize)
    {
        public PartKind Kind { get; } = kind;

        /// <summary>Where the text starts: a step's text starts right of its number.</summary>
        public double Left { get; } = left;

        public double FontSize { get; set; } = fontSize;

        public List<LayoutWord> Words { get; } = [];

        public LayoutImage? Image { get; init; }

        /// <summary>The words as a paragraph: one space between words, and words of one link as one run.</summary>
        public ImportedParagraph Paragraph()
        {
            var runs = new List<ImportedRun>();
            foreach (var word in Words)
            {
                var text = (runs.Count == 0 ? string.Empty : " ") + word.Text.Trim();
                if (runs.Count > 0 && runs[^1].Href == word.Href)
                {
                    runs[^1] = runs[^1] with { Text = runs[^1].Text + text };
                }
                else if (runs.Count > 0 && word.Href is not null)
                {
                    // The space before a link belongs to the text before it.
                    runs[^1] = runs[^1] with { Text = runs[^1].Text + " " };
                    runs.Add(new ImportedRun(word.Text.Trim(), word.Href));
                }
                else
                {
                    runs.Add(new ImportedRun(text, word.Href));
                }
            }

            return new ImportedParagraph(runs);
        }
    }
}
