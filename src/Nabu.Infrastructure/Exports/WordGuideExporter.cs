using System.Globalization;
using System.IO.Compression;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-04 (ADR 0061): a Word document of the guide, made with the Open XML SDK. The title, its details and the
/// description come first; then each step is an item of one numbered list that carries on through section headings
/// (Heading 1, so they are in Word's navigation pane, GEN-06) and callouts (EDT-07: shaded tables whose header row is
/// their label; a callout inside a step's text is one too, under the step's number). Each step's flattened screenshot
/// (PRV-02) follows its text, fitted to the page and described for
/// screen readers; the text is kept on the page of its screenshot. BRD-02: the workspace's logo heads the document,
/// its colour rules the title and colours the step numbers (darkened to 4.5:1 on white if it must be), and its footer
/// text heads every page's footer, over the title and the page number. The SDK keeps every part it writes in memory,
/// so the document is built with empty images and then copied into the output with the image files streamed in.
/// ADR 0074: a page is written the same way: its blocks as they are (smaller headings are Heading 2), and each guide
/// on it under its own heading, with a list of steps of its own that starts at 1. PAG-04: its table of contents
/// follows the title, a list of its headings, each a link to a bookmark on its heading (no field to update).
/// </summary>
internal sealed class WordGuideExporter(IStringLocalizer l) : IGuideExporter
{
    public ExportFormat Format => ExportFormat.Word;

    public async Task WriteAsync(ExportDocument guide, Stream output, ExportProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(progress);

        using var package = new MemoryStream();
        Dictionary<string, string> images;
        using (var document = WordprocessingDocument.Create(package, WordprocessingDocumentType.Document))
        {
            images = new WordGuideWriter(document, guide, l).Write();
        }

        await progress.ReportAsync(20, cancellationToken);
        package.Position = 0;
        await CopyWithImagesAsync(package, output, images, progress.Part(20, 100), cancellationToken);
        await progress.ReportAsync(100, cancellationToken);
    }

    /// <summary>
    /// Copies the package entry by entry into <paramref name="output"/>, writing each image part's file from disk in
    /// place of its empty placeholder. Images are stored (PNG is compressed already); the XML is compressed.
    /// </summary>
    internal static async Task CopyWithImagesAsync(Stream package, Stream output, IReadOnlyDictionary<string, string> images, ExportProgress progress, CancellationToken cancellationToken)
    {
        await using var source = await ZipArchive.CreateAsync(package, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        await using var target = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        var written = 0;
        foreach (var entry in source.Entries)
        {
            var isImage = images.TryGetValue(entry.FullName, out var path);
            var copy = target.CreateEntry(entry.FullName, isImage ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
            copy.LastWriteTime = entry.LastWriteTime;
            await using var to = await copy.OpenAsync(cancellationToken);
            await using var from = isImage
                ? new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)
                : await entry.OpenAsync(cancellationToken);
            await from.CopyToAsync(to, cancellationToken);
            if (isImage)
            {
                await progress.ReportAsync(++written * 100 / images.Count, cancellationToken);
            }
        }

        if (written != images.Count)
        {
            throw new InvalidOperationException("An image of the Word document was not found in its package.");
        }
    }
}

/// <summary>Writes the parts of one guide's Word document; returns the zip entry of each image part and its file.</summary>
internal sealed class WordGuideWriter(WordprocessingDocument document, ExportDocument guide, IStringLocalizer l)
{
    // A4 with margins of 2 cm, in twips (1/20 of a point); pictures in EMU (914,400 to the inch, 36,000 to the mm).
    private const int PageWidth = 11906;
    private const int PageHeight = 16838;
    private const int Margin = 1134;
    private const int ContentWidth = PageWidth - (2 * Margin);
    private const int StepIndent = 567;
    private const long EmuPerTwip = 635;
    private const long EmuPerPixel = 9525;
    private const long MaxPictureHeight = 190 * 36_000L;
    private const long MaxLogoWidth = 60 * 36_000L;
    private const long MaxLogoHeight = 15 * 36_000L;
    private const int FooterTitleLength = 80;

    /// <summary>Word keeps bookmark names of up to 40 characters, letters, digits and underscores.</summary>
    private const int BookmarkNameLength = 40;

    private readonly Dictionary<string, string> _images = new(StringComparer.Ordinal);
    private MainDocumentPart _main = null!;
    private HtmlToWord _html = null!;
    private WordNumbering _numbering = null!;
    private uint _pictures;
    private int _stepsList = WordNumbering.StepsId;
    private int _group;
    private int _bookmarks;

    public Dictionary<string, string> Write()
    {
        var brand = guide.Branding;
        var language = CultureInfo.CurrentUICulture.Name is { Length: > 0 } name ? name : "en";
        _main = document.AddMainDocumentPart();
        var numbering = _numbering = new WordNumbering(Nabu.Core.Workspaces.Branding.Hex(brand.AccentText), StepIndent);
        _main.AddNewPart<NumberingDefinitionsPart>().Numbering = numbering.Element;
        _main.AddNewPart<StyleDefinitionsPart>().Styles = WordStyles.Create(language, Nabu.Core.Workspaces.Branding.Hex(brand.Accent));
        _main.AddNewPart<DocumentSettingsPart>().Settings = new Settings(new Compatibility(new CompatibilitySetting
        {
            Name = CompatSettingNameValues.CompatibilityMode,
            Uri = "http://schemas.microsoft.com/office/word",
            Val = "15",
        }));
        _html = new HtmlToWord(_main, numbering);

        var body = new Body();
        if (brand.Logo is { } logo)
        {
            var (width, height) = Fit(logo, MaxLogoWidth, MaxLogoHeight);
            body.Append(new Paragraph(
                new ParagraphProperties { SpacingBetweenLines = new SpacingBetweenLines { After = "160" } },
                new Run(Picture(logo, width, height, brand.WorkspaceName ?? string.Empty))));
        }

        body.Append(Paragraph(WordStyles.Title, guide.Title));
        body.Append(Paragraph(WordStyles.Details, ExportText.Details(guide, l)));
        body.Append(_html.Convert(guide.DescriptionHtml, new WordBlock()));
        if (guide.HasContents)
        {
            // PAG-04 (ADR 0074): a page's table of contents, as in its viewer.
            body.Append(Paragraph(WordStyles.Heading1, l["Contents"]));
            foreach (var entry in guide.Contents)
            {
                var indent = new ParagraphProperties();
                if (entry.Level >= 2)
                {
                    indent.Indentation = new Indentation { Left = "360" };
                }

                body.Append(new Paragraph(
                    indent,
                    new Hyperlink(new Run(new RunProperties { RunStyle = new RunStyle { Val = WordStyles.Hyperlink } }, Text(entry.InstructionText)))
                    {
                        Anchor = BookmarkName(entry.Anchor!),
                        History = OnOffValue.FromBoolean(true),
                    }));
            }
        }

        foreach (var step in guide.Steps)
        {
            switch (step.Kind)
            {
                case StepKind.Section:
                    body.Append(Bookmarked(Paragraph(step.Level >= 2 ? WordStyles.Heading2 : WordStyles.Heading1, step.InstructionText), step.Anchor));
                    break;
                case StepKind.Callout:
                    var style = step.CalloutStyle ?? CalloutStyle.Note;
                    body.Append(KeptTogether(CalloutTable(style, _html.Convert(step.InstructionHtml, new WordBlock(0, WordStyles.Callout(style))), 0)));
                    break;
                default:
                    if (step.Number is { } number)
                    {
                        body.Append(KeptTogether(Step(step, number)));
                    }
                    else
                    {
                        body.Append(KeptTogether(Content(step)));
                    }

                    break;
            }
        }

        body.Append(new SectionProperties(
            new FooterReference { Type = HeaderFooterValues.Default, Id = AddFooter() },
            new PageSize { Width = PageWidth, Height = PageHeight },
            new PageMargin { Top = Margin, Right = Margin, Bottom = Margin, Left = Margin, Header = 567, Footer = 567, Gutter = 0 }));
        _main.Document = new Document(body);

        var properties = document.PackageProperties;
        properties.Title = WordText.Clean(guide.Title);
        properties.Creator = WordText.Clean(guide.OwnerName);
        properties.Language = language;
        properties.Created = DateTime.SpecifyKind(guide.CreatedUtc, DateTimeKind.Utc);
        properties.Modified = DateTime.SpecifyKind(guide.UpdatedUtc, DateTimeKind.Utc);
        return _images;
    }

    /// <summary>
    /// A step: its text, the first paragraph numbered, then its screenshot, all indented under the number. EDT-07: the
    /// callouts in its text are tables, indented alike.
    /// </summary>
    private List<OpenXmlCompositeElement> Step(ExportStep step, int number)
    {
        var elements = _html.ConvertStep(step.InstructionHtml, new WordBlock(StepIndent), (style, paragraphs) => CalloutTable(style, paragraphs, StepIndent));
        if (elements.Count == 0 || elements[0] is not Paragraph start || start.ParagraphProperties?.NumberingProperties is not null)
        {
            // An empty step, or one that starts with a list or a callout, still has its number on a line of its own.
            elements.Insert(0, new Paragraph(HtmlToWord.Properties(new WordBlock(StepIndent))));
        }

        // ADR 0074: each guide on a page numbers its steps from 1.
        if (step.Group != _group)
        {
            _group = step.Group;
            _stepsList = _numbering.NewStepsList();
        }

        var first = ((Paragraph)elements[0]).ParagraphProperties ??= new ParagraphProperties();
        first.NumberingProperties = new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = _stepsList });
        first.Indentation = new Indentation { Left = StepIndent.ToString(CultureInfo.InvariantCulture), Hanging = StepIndent.ToString(CultureInfo.InvariantCulture) };

        if (step.Image is { } image)
        {
            var available = (ContentWidth - StepIndent) * EmuPerTwip;
            var (width, height) = Fit(image, available, MaxPictureHeight);
            elements.Add(new Paragraph(
                HtmlToWord.Properties(new WordBlock(StepIndent, WordStyles.Picture)),
                new Run(Picture(image, width, height, ScreenshotText.Alt(l, number, step.InstructionText)))));
        }

        return elements;
    }

    /// <summary>ADR 0074: a block of a page as it is: its rich text, or its image described by its alternative text.</summary>
    private List<Paragraph> Content(ExportStep step)
    {
        var paragraphs = _html.Convert(step.InstructionHtml, new WordBlock());
        if (step.Image is { } image)
        {
            var (width, height) = Fit(image, ContentWidth * EmuPerTwip, MaxPictureHeight);
            paragraphs.Add(new Paragraph(
                HtmlToWord.Properties(new WordBlock(0, WordStyles.Picture)),
                new Run(Picture(image, width, height, step.InstructionText))));
        }

        return paragraphs;
    }

    /// <summary>
    /// EDT-07 and EXP-04 (ADR 0061 amended): a callout as a one-column table shaded in its style's colours, indented by
    /// <paramref name="indent"/> twips. Its first row is a header row holding the label in bold (so Word's accessibility
    /// checker and screen readers find a header, and the label repeats if the callout runs onto another page); the
    /// second holds <paramref name="paragraphs"/>. The two rows share one box. An empty paragraph after the table keeps
    /// it apart from what follows (Word joins tables that touch) and spaces it like a paragraph.
    /// </summary>
    private IEnumerable<OpenXmlCompositeElement> CalloutTable(CalloutStyle style, List<Paragraph> paragraphs, int indent)
    {
        var (fill, border, _) = WordStyles.CalloutColours(style);
        var width = (ContentWidth - indent).ToString(CultureInfo.InvariantCulture);
        var label = Callouts.Label(style, l);
        if (paragraphs.Count == 0)
        {
            paragraphs.Add(new Paragraph(HtmlToWord.Properties(new WordBlock(0, WordStyles.Callout(style)))));
        }

        TableCell Cell(IEnumerable<Paragraph> content) => new(
        [
            new TableCellProperties(
                new TableCellWidth { Width = width, Type = TableWidthUnitValues.Dxa },
                new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = fill }),
            .. content,
        ]);

        var heading = new Paragraph(
            HtmlToWord.Properties(new WordBlock(0, WordStyles.Callout(style))),
            new Run(new RunProperties { Bold = new Bold() }, Text(label)));
        var table = new Table(
            new TableProperties(
                new TableWidth { Width = width, Type = TableWidthUnitValues.Dxa },
                new TableIndentation { Width = indent, Type = TableWidthUnitValues.Dxa },
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = border },
                    new LeftBorder { Val = BorderValues.Single, Size = 24, Space = 0, Color = border },
                    new BottomBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = border },
                    new RightBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = border },
                    new InsideHorizontalBorder { Val = BorderValues.Nil },
                    new InsideVerticalBorder { Val = BorderValues.Nil }),
                new TableLayout { Type = TableLayoutValues.Fixed },
                new TableCellMarginDefault(
                    new TopMargin { Width = "57", Type = TableWidthUnitValues.Dxa },
                    new TableCellLeftMargin { Width = 142, Type = TableWidthValues.Dxa },
                    new BottomMargin { Width = "57", Type = TableWidthUnitValues.Dxa },
                    new TableCellRightMargin { Width = 142, Type = TableWidthValues.Dxa }),
                new TableLook { Val = "0420", FirstRow = true, LastRow = false, FirstColumn = false, LastColumn = false, NoHorizontalBand = true, NoVerticalBand = true },
                new TableCaption { Val = WordText.Clean(label) }),
            new TableGrid(new GridColumn { Width = width }),
            new TableRow(new TableRowProperties(new CantSplit(), new TableHeader()), Cell([heading])),
            new TableRow(Cell(paragraphs)));
        var spacer = new Paragraph(new ParagraphProperties(
            new SpacingBetweenLines { Before = "0", After = "0", Line = "120", LineRule = LineSpacingRuleValues.Exact }));
        return [table, spacer];
    }

    /// <summary>
    /// Keeps a step or callout on one page where it fits: every paragraph but the last (those in its tables too) keeps
    /// with the next.
    /// </summary>
    private static List<OpenXmlCompositeElement> KeptTogether(IEnumerable<OpenXmlCompositeElement> elements)
    {
        var list = elements.ToList();
        var paragraphs = list.SelectMany(e => e is Paragraph paragraph ? [paragraph] : e.Descendants<Paragraph>()).ToList();
        foreach (var paragraph in paragraphs.Take(paragraphs.Count - 1))
        {
            (paragraph.ParagraphProperties ??= new ParagraphProperties()).KeepNext = new KeepNext();
        }

        return list;
    }

    /// <summary>
    /// The footer of every page: the footer text, if the workspace has one, over the title and "page / pages", over
    /// "Made with Nabu" unless the workspace turned it off (BRD-04, ADR 0080).
    /// </summary>
    private string AddFooter()
    {
        var footer = new Footer();
        if (guide.Branding.Footer is { } text)
        {
            footer.Append(new Paragraph(
                new ParagraphProperties { ParagraphStyleId = new ParagraphStyleId { Val = WordStyles.Footer }, Justification = new Justification { Val = JustificationValues.Center } },
                new Run(Text(text))));
        }

        var title = guide.Title.Length > FooterTitleLength ? guide.Title[..FooterTitleLength].TrimEnd() + "…" : guide.Title;
        footer.Append(new Paragraph(
            new ParagraphProperties
            {
                ParagraphStyleId = new ParagraphStyleId { Val = WordStyles.Footer },
                Tabs = new Tabs(new TabStop { Val = TabStopValues.Right, Position = ContentWidth }),
            },
            new Run(Text(title)),
            new Run(new TabChar()),
            new SimpleField(new Run(Text("1"))) { Instruction = " PAGE " },
            new Run(Text(" / ")),
            new SimpleField(new Run(Text("1"))) { Instruction = " NUMPAGES " }));
        if (guide.Branding.Credit)
        {
            footer.Append(new Paragraph(
                new ParagraphProperties { ParagraphStyleId = new ParagraphStyleId { Val = WordStyles.Footer }, Justification = new Justification { Val = JustificationValues.Center } },
                new Run(Text(l["Made with Nabu"]))));
        }

        var part = _main.AddNewPart<FooterPart>();
        part.Footer = footer;
        return _main.GetIdOfPart(part);
    }

    /// <summary>An inline picture of <paramref name="image"/>, described by <paramref name="description"/>, with a thin border.</summary>
    private Drawing Picture(ExportImage image, long width, long height, string description)
    {
        var part = _main.AddImagePart(ImagePartType.Png);
        using (var placeholder = new MemoryStream([]))
        {
            part.FeedData(placeholder);
        }

        _images[part.Uri.OriginalString.TrimStart('/')] = guide.ImagePath(image);
        var id = ++_pictures;
        var name = WordText.Clean(description);
        return new Drawing(new DW.Inline(
            new DW.Extent { Cx = width, Cy = height },
            new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
            new DW.DocProperties { Id = id, Name = "Picture " + id.ToString(CultureInfo.InvariantCulture), Description = name },
            new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
            new A.Graphic(new A.GraphicData(
                new PIC.Picture(
                    new PIC.NonVisualPictureProperties(
                        new PIC.NonVisualDrawingProperties { Id = 0U, Name = image.FileName },
                        new PIC.NonVisualPictureDrawingProperties()),
                    new PIC.BlipFill(new A.Blip { Embed = _main.GetIdOfPart(part) }, new A.Stretch(new A.FillRectangle())),
                    new PIC.ShapeProperties(
                        new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = width, Cy = height }),
                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle },
                        new A.Outline(new A.SolidFill(new A.RgbColorModelHex { Val = "DEE2E6" })) { Width = 9525 })))
            { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
        {
            DistanceFromTop = 0U,
            DistanceFromBottom = 0U,
            DistanceFromLeft = 0U,
            DistanceFromRight = 0U,
        });
    }

    /// <summary>The image's size at 96 dpi, made smaller (never larger) to fit in the box, its proportions kept.</summary>
    private static (long Width, long Height) Fit(ExportImage image, long maxWidth, long maxHeight)
    {
        var width = Math.Max(1, image.Width) * EmuPerPixel;
        var height = Math.Max(1, image.Height) * EmuPerPixel;
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        return ((long)(width * scale), Math.Max(1L, (long)(height * scale)));
    }

    /// <summary>PAG-04: puts a bookmark named after <paramref name="anchor"/> around a heading's text, when it has one.</summary>
    private Paragraph Bookmarked(Paragraph heading, string? anchor)
    {
        if (anchor is null)
        {
            return heading;
        }

        var id = (++_bookmarks).ToString(CultureInfo.InvariantCulture);
        heading.InsertAfter(new BookmarkStart { Name = BookmarkName(anchor), Id = id }, heading.ParagraphProperties);
        heading.Append(new BookmarkEnd { Id = id });
        return heading;
    }

    /// <summary>A bookmark name Word accepts for an anchor: <c>h-0f…</c> becomes <c>h_0f…</c>.</summary>
    private static string BookmarkName(string anchor)
    {
        var name = anchor.Replace('-', '_');
        return name.Length > BookmarkNameLength ? name[..BookmarkNameLength] : name;
    }

    private static Paragraph Paragraph(string style, string text) =>
        new(new ParagraphProperties { ParagraphStyleId = new ParagraphStyleId { Val = style } }, new Run(Text(text)));

    private static Text Text(string text) => new(WordText.Clean(text)) { Space = SpaceProcessingModeValues.Preserve };
}
