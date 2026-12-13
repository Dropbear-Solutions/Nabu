using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Nabu.Core.Imports;
using A = DocumentFormat.OpenXml.Drawing;
using Wp = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Nabu.Infrastructure.Imports;

/// <summary>
/// EXP-10 (ADR 0089): reads a guide from a Word document as Scribe exports it ("Export to Microsoft Word"): the title as
/// a heading, the description as text, each step as a paragraph of a numbered list, and its screenshot in the
/// paragraph after it. Paragraphs are read in order, including those in tables; links keep their addresses.
/// </summary>
internal static partial class ScribeWordReader
{
    /// <summary>The most characters one part of the document may hold, so a crafted part cannot exhaust memory.</summary>
    private const long MaxCharactersInPart = 16L * 1024 * 1024;

    /// <summary>
    /// Reads <paramref name="file"/>, a seekable stream of a .docx file. A picture larger than
    /// <paramref name="maxImageBytes"/>, and any picture once <paramref name="maxTotalImageBytes"/> have been read, is
    /// kept without its data, as one that cannot be read.
    /// </summary>
    /// <exception cref="ImportFileException">The file is not a Word document that can be read.</exception>
    public static ImportedDocument Read(Stream file, long maxImageBytes, long maxTotalImageBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        WordprocessingDocument document;
        try
        {
            document = WordprocessingDocument.Open(file, false, new OpenSettings { MaxCharactersInPart = MaxCharactersInPart, AutoSave = false });
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or IOException or FileFormatException or InvalidOperationException or ArgumentException)
        {
            throw new ImportFileException(ImportFileProblem.Unreadable, ex);
        }

        using (document)
        {
            try
            {
                return Read(document, maxImageBytes, maxTotalImageBytes, cancellationToken);
            }
            catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or IOException or FileFormatException or System.Xml.XmlException or InvalidOperationException)
            {
                throw new ImportFileException(ImportFileProblem.Unreadable, ex);
            }
        }
    }

    private static ImportedDocument Read(WordprocessingDocument document, long maxImageBytes, long maxTotalImageBytes, CancellationToken cancellationToken)
    {
        var main = document.MainDocumentPart ?? throw new ImportFileException(ImportFileProblem.Unreadable);
        var body = main.Document?.Body ?? throw new ImportFileException(ImportFileProblem.Unreadable);
        var styles = new StyleChain(main.StyleDefinitionsPart?.Styles);
        var numbering = main.NumberingDefinitionsPart?.Numbering;
        var pictures = new PictureReader(main, maxImageBytes, maxTotalImageBytes);

        var paragraphs = new List<(Paragraph Paragraph, ImportedParagraph Text, ParagraphRole Role)>();
        foreach (var paragraph in body.Descendants<Paragraph>())
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A text box's paragraphs belong to its picture, and what Word keeps for older versions repeats the rest.
            if (InPicture(paragraph))
            {
                continue;
            }

            paragraphs.Add((paragraph, TextOf(paragraph, main), RoleOf(paragraph, styles, numbering)));
        }

        // A document without a numbered list may number its steps in their text: "1. Click Save".
        var numberedInText = !paragraphs.Any(p => p.Role == ParagraphRole.Numbered) && paragraphs.Any(p => NumberedText(p.Text) is not null);
        var blocks = new List<ImportBlock>();
        var expected = 1;
        foreach (var (paragraph, text, role) in paragraphs)
        {
            var kind = role switch
            {
                ParagraphRole.Title => ImportBlockKind.Title,
                ParagraphRole.Heading => ImportBlockKind.Heading,
                ParagraphRole.Numbered => ImportBlockKind.Step,
                _ => ImportBlockKind.Text,
            };

            var content = text;
            if (numberedInText && kind == ImportBlockKind.Text && NumberedText(text) is { } numbered && numbered.Number == expected)
            {
                kind = ImportBlockKind.Step;
                content = numbered.Text;
                expected++;
            }

            blocks.Add(ImportBlock.Of(kind, content));
            foreach (var image in pictures.In(paragraph))
            {
                blocks.Add(ImportBlock.Picture(image));
            }
        }

        var title = document.PackageProperties.Title;
        return new ImportedDocument(ImportedGuide.Assemble(blocks), string.IsNullOrWhiteSpace(title) ? null : title.Trim());
    }

    /// <summary>The paragraph's text in order, with tabs and line breaks as spaces and links with their addresses.</summary>
    private static ImportedParagraph TextOf(Paragraph paragraph, MainDocumentPart main)
    {
        var runs = new List<ImportedRun>();
        foreach (var run in paragraph.Descendants<Run>())
        {
            // Text in a picture's text box belongs to the picture, and deleted text to nobody.
            if (InPicture(run) || run.Ancestors<DeletedRun>().Any())
            {
                continue;
            }

            var text = new StringBuilder();
            foreach (var element in run.ChildElements)
            {
                switch (element)
                {
                    case Text t:
                        text.Append(t.Text);
                        break;
                    case TabChar or Break or CarriageReturn:
                        text.Append(' ');
                        break;
                    case NoBreakHyphen:
                        text.Append('-');
                        break;
                }
            }

            if (text.Length > 0)
            {
                runs.Add(new ImportedRun(text.ToString(), LinkOf(run, main)));
            }
        }

        return new ImportedParagraph(runs);
    }

    /// <summary>
    /// Whether <paramref name="element"/> is inside a picture (a text box) or inside what Word writes for its older
    /// versions in place of something newer, which repeats it.
    /// </summary>
    private static bool InPicture(OpenXmlElement element) =>
        element.Ancestors().Any(a => a is Drawing or Picture or AlternateContentFallback);

    /// <summary>The http or https address of the link <paramref name="run"/> is in, if any.</summary>
    private static string? LinkOf(Run run, MainDocumentPart main)
    {
        var hyperlink = run.Ancestors<Hyperlink>().FirstOrDefault();
        if (hyperlink?.Id?.Value is not { } id)
        {
            return null;
        }

        var relationship = main.HyperlinkRelationships.FirstOrDefault(r => r.Id == id);
        return relationship is null ? null : ImportedText.WebAddress(relationship.Uri.OriginalString);
    }

    private static ParagraphRole RoleOf(Paragraph paragraph, StyleChain styles, Numbering? numbering)
    {
        var properties = paragraph.ParagraphProperties;
        var styleId = properties?.ParagraphStyleId?.Val?.Value;
        if (styles.IsTitle(styleId))
        {
            return ParagraphRole.Title;
        }

        if (styles.IsHeading(styleId) || properties?.OutlineLevel?.Val?.Value is >= 0 and < 9)
        {
            return ParagraphRole.Heading;
        }

        // Numbering set on the paragraph decides over its style's; numId 0 takes the style's numbering away.
        var direct = properties?.NumberingProperties;
        var (numberId, level) = direct?.NumberingId?.Val?.Value is { } id
            ? (id, direct.NumberingLevelReference?.Val?.Value ?? 0)
            : styles.NumberingOf(styleId);
        if (numberId is > 0 && level == 0 && IsCounted(numbering, numberId.Value, level))
        {
            return ParagraphRole.Numbered;
        }

        return styles.IsNumberedListStyle(styleId) && numberId is null ? ParagraphRole.Numbered : ParagraphRole.Text;
    }

    /// <summary>Whether a list counts (1, 2, 3; a, b, c) rather than showing bullets; true when it cannot be told.</summary>
    private static bool IsCounted(Numbering? numbering, int numberId, int level)
    {
        var instance = numbering?.Elements<NumberingInstance>().FirstOrDefault(n => n.NumberID?.Value == numberId);
        var abstractId = instance?.AbstractNumId?.Val?.Value;
        var definition = numbering?.Elements<AbstractNum>().FirstOrDefault(a => a.AbstractNumberId?.Value == abstractId);
        var format = definition?.Elements<Level>().FirstOrDefault(l => l.LevelIndex?.Value == level)?.NumberingFormat?.Val?.Value;
        return format is null || (format != NumberFormatValues.Bullet && format != NumberFormatValues.None);
    }

    private static (int Number, ImportedParagraph Text)? NumberedText(ImportedParagraph paragraph)
    {
        var match = NumberedTextPattern().Match(paragraph.Text);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        // Drop the number and what follows it from the runs, keeping their links.
        var skip = match.Length;
        var runs = new List<ImportedRun>();
        foreach (var run in paragraph.Runs)
        {
            if (skip >= run.Text.Length)
            {
                skip -= run.Text.Length;
                continue;
            }

            runs.Add(run with { Text = run.Text[skip..] });
            skip = 0;
        }

        return (number, new ImportedParagraph(runs));
    }

    [GeneratedRegex(@"^\s*(\d{1,3})[.)]\s+", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedTextPattern();

    private enum ParagraphRole
    {
        Text,
        Title,
        Heading,
        Numbered,
    }

    /// <summary>What a paragraph style is, following the styles it is based on.</summary>
    private sealed class StyleChain(Styles? styles)
    {
        private readonly Dictionary<string, Style> _byId = (styles?.Elements<Style>() ?? [])
            .Where(s => s.StyleId?.Value is not null && (s.Type?.Value is null || s.Type.Value == StyleValues.Paragraph))
            .GroupBy(s => s.StyleId!.Value!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        public bool IsTitle(string? styleId) => Chain(styleId).Any(s => Is(s, "Title", "title"));

        public bool IsHeading(string? styleId) => Chain(styleId).Any(s =>
            Enumerable.Range(1, 9).Any(n => Is(s, "Heading" + n, "heading " + n))
            || s.StyleParagraphProperties?.OutlineLevel?.Val?.Value is >= 0 and < 9);

        /// <summary>Word's "List Number" styles, which number their paragraphs.</summary>
        public bool IsNumberedListStyle(string? styleId) => Chain(styleId).Any(s =>
            s.StyleId?.Value?.StartsWith("ListNumber", StringComparison.Ordinal) == true
            || s.StyleName?.Val?.Value?.StartsWith("List Number", StringComparison.OrdinalIgnoreCase) == true);

        public (int? Number, int Level) NumberingOf(string? styleId)
        {
            var numbering = Chain(styleId).Select(s => s.StyleParagraphProperties?.NumberingProperties).FirstOrDefault(n => n?.NumberingId is not null);
            return numbering is null ? (null, 0) : (numbering.NumberingId!.Val?.Value, numbering.NumberingLevelReference?.Val?.Value ?? 0);
        }

        private static bool Is(Style style, string id, string name) =>
            style.StyleId?.Value == id || string.Equals(style.StyleName?.Val?.Value, name, StringComparison.OrdinalIgnoreCase);

        private IEnumerable<Style> Chain(string? styleId)
        {
            // At most ten styles up, so a loop of styles based on each other ends.
            for (var depth = 0; depth < 10 && styleId is not null && _byId.TryGetValue(styleId, out var style); depth++)
            {
                yield return style;
                styleId = style.BasedOn?.Val?.Value;
            }
        }
    }

    /// <summary>The pictures of a paragraph (DrawingML or VML), read from their parts within the limits.</summary>
    private sealed class PictureReader(MainDocumentPart main, long maxImageBytes, long maxTotalImageBytes)
    {
        private long _read;

        public IEnumerable<ImportedImage> In(Paragraph paragraph)
        {
            foreach (var drawing in paragraph.Descendants<Drawing>().Where(d => !d.Ancestors<AlternateContentFallback>().Any()))
            {
                var blip = drawing.Descendants<A.Blip>().FirstOrDefault();
                var width = drawing.Descendants<Wp.Extent>().FirstOrDefault()?.Cx?.Value ?? 0;
                if (blip?.Embed?.Value is { } id)
                {
                    yield return Load(id, width);
                }
            }

            // Pictures saved by older versions of Word: their width is in their shape's style, which is not read (0, unknown).
            foreach (var data in paragraph.Descendants<DocumentFormat.OpenXml.Vml.ImageData>().Where(d => !d.Ancestors<AlternateContentFallback>().Any()))
            {
                if (data.RelationshipId?.Value is { } id)
                {
                    yield return Load(id, 0);
                }
            }
        }

        private ImportedImage Load(string relationshipId, double width)
        {
            var data = main.TryGetPartById(relationshipId, out var part) && part is ImagePart image ? ReadLimited(image) : null;
            return new ImportedImage(data, width);
        }

        private byte[]? ReadLimited(ImagePart part)
        {
            using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int count;
            while ((count = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + count > maxImageBytes || _read + buffer.Length + count > maxTotalImageBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, count);
            }

            _read += buffer.Length;
            return buffer.ToArray();
        }
    }
}
