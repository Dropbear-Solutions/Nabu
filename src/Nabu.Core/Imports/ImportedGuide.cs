using Nabu.Core.Guides;

namespace Nabu.Core.Imports;

/// <summary>EXP-10: a piece of imported text, with the address it links to (http or https only), if any.</summary>
public sealed record ImportedRun(string Text, string? Href = null);

/// <summary>EXP-10: a paragraph of imported text, as runs that do or do not link somewhere.</summary>
public sealed record ImportedParagraph(IReadOnlyList<ImportedRun> Runs)
{
    public ImportedParagraph(string text)
        : this([new ImportedRun(text)])
    {
    }

    /// <summary>The paragraph's text, without its links.</summary>
    public string Text => string.Concat(Runs.Select(r => r.Text));

    public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
}

/// <summary>
/// EXP-10: a picture found in an imported file, as it was encoded there (JPEG or PNG), not yet checked. Its
/// <see cref="Data"/> is null when it is encoded in a way Nabu cannot read. <see cref="DisplayWidth"/> is how wide the
/// file shows it, in any unit the whole file uses alike, or 0 when that is not known: a picture much narrower than the
/// widest is a logo, not a screenshot.
/// </summary>
public sealed record ImportedImage(byte[]? Data, double DisplayWidth);

/// <summary>EXP-10: what a block of an imported file is, before it becomes a title, a description or a row.</summary>
public enum ImportBlockKind
{
    /// <summary>The document's title, where the file says so (Word's Title style).</summary>
    Title,

    /// <summary>A heading: the guide's title when it comes first, otherwise a section heading (GEN-06).</summary>
    Heading,

    /// <summary>A numbered step's text.</summary>
    Step,

    /// <summary>Other text: the guide's description before the first step, a callout after it (EDT-07).</summary>
    Text,

    /// <summary>A picture: the screenshot of the step before it.</summary>
    Image,
}

/// <summary>EXP-10: one block of an imported file, in reading order.</summary>
public sealed record ImportBlock(ImportBlockKind Kind, ImportedParagraph? Paragraph = null, ImportedImage? Image = null)
{
    public static ImportBlock Of(ImportBlockKind kind, ImportedParagraph paragraph) => new(kind, paragraph);

    public static ImportBlock Picture(ImportedImage image) => new(ImportBlockKind.Image, Image: image);
}

/// <summary>EXP-10: a row of an imported guide: a step with its screenshot, a section heading or a callout.</summary>
public sealed record ImportedRow(StepKind Kind, ImportedParagraph Text, ImportedImage? Image = null, CalloutStyle? CalloutStyle = null);

/// <summary>
/// EXP-10: a guide read from another tool's export, before it is checked and stored: its title (null when the file
/// has none), its description's paragraphs and its rows in order.
/// </summary>
public sealed record ImportedGuide(string? Title, IReadOnlyList<ImportedParagraph> Description, IReadOnlyList<ImportedRow> Rows)
{
    public int StepCount => Rows.Count(r => r.Kind == StepKind.Step);

    /// <summary>
    /// Puts the blocks of a file together as a guide. The first heading before any step is the title; text before the
    /// first step is the description, and after it a callout (a tip, a note or a warning, by its first word). A picture
    /// is the screenshot of the step before it; pictures before the first step (a logo, a cover), pictures much narrower
    /// than the widest in the file (a logo in a page's corner) and a second picture for one step are left out.
    /// </summary>
    public static ImportedGuide Assemble(IEnumerable<ImportBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        var list = blocks.Where(b => b.Kind == ImportBlockKind.Image ? b.Image is not null : b.Paragraph is { IsEmpty: false }).ToList();
        var widest = list.Where(b => b.Kind == ImportBlockKind.Image).Select(b => b.Image!.DisplayWidth).DefaultIfEmpty(0).Max();
        bool IsScreenshot(ImportedImage image) => image.DisplayWidth <= 0 || image.DisplayWidth >= widest * MinScreenshotShare;

        string? title = null;
        var description = new List<ImportedParagraph>();
        var rows = new List<ImportedRow>();
        var lastStep = -1;
        foreach (var block in list)
        {
            switch (block.Kind)
            {
                case ImportBlockKind.Title or ImportBlockKind.Heading when title is null && rows.Count == 0 && description.Count == 0:
                    title = Clean(block.Paragraph!.Text);
                    break;
                case ImportBlockKind.Title or ImportBlockKind.Heading:
                    rows.Add(new ImportedRow(StepKind.Section, Tidy(block.Paragraph!)));
                    break;
                case ImportBlockKind.Step:
                    rows.Add(new ImportedRow(StepKind.Step, Tidy(block.Paragraph!)));
                    lastStep = rows.Count - 1;
                    break;
                case ImportBlockKind.Text when lastStep < 0 && rows.Count == 0:
                    description.Add(Tidy(block.Paragraph!));
                    break;
                case ImportBlockKind.Text:
                    var text = Tidy(block.Paragraph!);
                    rows.Add(new ImportedRow(StepKind.Callout, text, CalloutStyle: CalloutOf(text.Text)));
                    break;
                case ImportBlockKind.Image when lastStep >= 0 && rows[lastStep].Image is null && IsScreenshot(block.Image!):
                    rows[lastStep] = rows[lastStep] with { Image = block.Image };
                    break;
            }
        }

        return new ImportedGuide(title, description, rows);
    }

    /// <summary>A picture narrower than this share of the widest picture in the file is not a screenshot.</summary>
    public const double MinScreenshotShare = 0.35;

    /// <summary>EDT-07: the look of a callout, from the word it starts with ("Tip:", "Warning!"); a note otherwise.</summary>
    public static CalloutStyle CalloutOf(string text)
    {
        var first = new string([.. (text ?? string.Empty).TrimStart().TakeWhile(char.IsLetter)]);
        return first.ToUpperInvariant() switch
        {
            "TIP" or "HINT" => CalloutStyle.Tip,
            "WARNING" or "ALERT" or "CAUTION" or "IMPORTANT" => CalloutStyle.Warning,
            "DANGER" => CalloutStyle.Danger,
            _ => CalloutStyle.Note,
        };
    }

    /// <summary>Text on one line, with runs of white space (line breaks included) as one space.</summary>
    public static string Clean(string text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The paragraph with neighbouring runs of one link joined, white space tidied and empty runs dropped.</summary>
    public static ImportedParagraph Tidy(ImportedParagraph paragraph)
    {
        ArgumentNullException.ThrowIfNull(paragraph);
        var runs = new List<ImportedRun>();
        foreach (var run in paragraph.Runs.Where(r => r.Text.Length > 0))
        {
            var text = System.Text.RegularExpressions.Regex.Replace(run.Text, @"\s+", " ");
            if (runs.Count > 0 && runs[^1].Href == run.Href)
            {
                runs[^1] = runs[^1] with { Text = runs[^1].Text + text };
            }
            else
            {
                runs.Add(run with { Text = text });
            }
        }

        if (runs.Count > 0)
        {
            runs[0] = runs[0] with { Text = runs[0].Text.TrimStart() };
            runs[^1] = runs[^1] with { Text = runs[^1].Text.TrimEnd() };
        }

        return new ImportedParagraph([.. runs.Where(r => r.Text.Length > 0)]);
    }
}
