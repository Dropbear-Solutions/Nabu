using System.IO.Compression;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Nabu.Core.Guides;
using Nabu.Core.Imports;
using Nabu.Infrastructure.Imports;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace Nabu.UnitTests.Imports;

/// <summary>
/// EXP-10 (ADR 0090): reading a guide from a Word document laid out as Scribe's "Export to Microsoft Word" writes it: a
/// logo, the title in Heading 1, the description, then each step as a paragraph in the List Number style followed by a
/// paragraph holding its screenshot (none for a typing step).
/// </summary>
public sealed class ScribeWordReaderTests
{
    private const long Wide = 5_486_400;
    private const long Narrow = 1_271_016;

    [Fact]
    public void A_scribe_word_export_gives_its_title_description_steps_links_and_screenshots()
    {
        var file = Docx((main, body) =>
        {
            body.Append(
                PictureParagraph(main, 1, Narrow),
                Styled("Heading1", "Exporting the Billable Expenses report"),
                new Paragraph(new Run(new Text("Learn how to export the report."))),
                Styled("ListNumber", new Run(new Text("Navigate to ") { Space = SpaceProcessingModeValues.Preserve }), Link(main, "https://go.example.com/app/homepage")),
                PictureParagraph(main, 2, Wide),
                Styled("ListNumber", "Click \"Reporting\""),
                PictureParagraph(main, 3, Wide),
                Styled("ListNumber", "Type \"Billable Expenses\""),
                Styled("ListNumber", "Click \"Export\""),
                PictureParagraph(main, 4, Wide));
        });

        var document = Read(file);

        document.PropertiesTitle.Should().Be("Exporting the Billable Expenses report (properties)");
        document.Guide.Title.Should().Be("Exporting the Billable Expenses report");
        document.Guide.Description.Select(p => p.Text).Should().Equal("Learn how to export the report.");
        document.Guide.Rows.Select(r => (r.Kind, r.Text.Text, r.Image?.Data?[^1])).Should().Equal(
            (StepKind.Step, "Navigate to https://go.example.com/app/homepage", (byte)2),
            (StepKind.Step, "Click \"Reporting\"", (byte)3),
            (StepKind.Step, "Type \"Billable Expenses\"", null),
            (StepKind.Step, "Click \"Export\"", (byte)4));
        document.Guide.Rows[0].Text.Runs.Should().Equal(new ImportedRun("Navigate to "), new ImportedRun("https://go.example.com/app/homepage", "https://go.example.com/app/homepage"));
    }

    [Fact]
    public void Headings_after_the_first_step_are_sections_and_bullets_and_other_text_are_callouts()
    {
        var file = Docx((main, body) =>
        {
            body.Append(
                Styled("Title", "Order a laptop"),
                Styled("ListNumber", "Click \"Order\""),
                Styled("Heading2", "Paying"),
                Styled("ListBullet", "Have your card ready"),
                new Paragraph(new Run(new Text("Tip: the card is in the safe."))),
                Numbered(1, "Click \"Pay\""));
        });

        var guide = Read(file).Guide;

        guide.Title.Should().Be("Order a laptop");
        guide.Rows.Select(r => (r.Kind, r.Text.Text, r.CalloutStyle)).Should().Equal(
            (StepKind.Step, "Click \"Order\"", null),
            (StepKind.Section, "Paying", null),
            (StepKind.Callout, "Have your card ready", CalloutStyle.Note),
            (StepKind.Callout, "Tip: the card is in the safe.", CalloutStyle.Tip),
            (StepKind.Step, "Click \"Pay\"", null));
    }

    [Fact]
    public void Steps_numbered_in_their_text_are_steps_when_the_document_has_no_numbered_list()
    {
        var file = Docx((main, body) =>
        {
            body.Append(
                Styled("Heading1", "Order a laptop"),
                new Paragraph(new Run(new Text("1. Click \"Order\""))),
                PictureParagraph(main, 1, Wide),
                new Paragraph(new Run(new Text("2) Type \"Laptop\""))),
                new Paragraph(new Run(new Text("4. Not the next number"))));
        });

        var guide = Read(file).Guide;

        guide.Rows.Select(r => (r.Kind, r.Text.Text, r.Image is not null)).Should().Equal(
            (StepKind.Step, "Click \"Order\"", true),
            (StepKind.Step, "Type \"Laptop\"", false),
            (StepKind.Callout, "4. Not the next number", false));
    }

    [Fact]
    public void A_picture_larger_than_allowed_is_kept_without_its_data()
    {
        var file = Docx((main, body) => body.Append(Styled("ListNumber", "Click \"Save\""), PictureParagraph(main, 1, Wide, size: 5000)));

        using var stream = new MemoryStream(file);
        var guide = ScribeWordReader.Read(stream, maxImageBytes: 1000, maxTotalImageBytes: 10_000, TestContext.Current.CancellationToken).Guide;

        guide.Rows.Should().ContainSingle().Which.Image.Should().BeEquivalentTo(new ImportedImage(null, Wide));
    }

    [Fact]
    public void A_zip_that_is_not_a_word_document_cannot_be_read()
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = new StreamWriter(archive.CreateEntry("readme.txt").Open());
            entry.Write("Not a document");
        }

        zip.Position = 0;
        var read = () => ScribeWordReader.Read(zip, 1000, 10_000, TestContext.Current.CancellationToken);

        read.Should().Throw<ImportFileException>().Which.Problem.Should().Be(ImportFileProblem.Unreadable);
    }

    private static ImportedDocument Read(byte[] file)
    {
        using var stream = new MemoryStream(file);
        return ScribeWordReader.Read(stream, 1_000_000, 10_000_000, TestContext.Current.CancellationToken);
    }

    /// <summary>A .docx with Word's styles for the headings and lists, and numbering 1 (decimal) and 2 (bullets).</summary>
    private static byte[] Docx(Action<MainDocumentPart, Body> fill)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            document.PackageProperties.Title = "Exporting the Billable Expenses report (properties)";
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body());
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                Style("Normal", "Normal", null),
                Style("Title", "Title", null),
                Style("Heading1", "heading 1", null, outline: 0),
                Style("Heading2", "heading 2", null, outline: 1),
                Style("ListNumber", "List Number", 1),
                Style("ListBullet", "List Bullet", 2));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                AbstractList(0, NumberFormatValues.Decimal),
                AbstractList(1, NumberFormatValues.Bullet),
                new NumberingInstance(new AbstractNumId { Val = 0 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 2 });
            fill(main, main.Document.Body!);
            main.Document.Save();
        }

        return stream.ToArray();
    }

    private static Style Style(string id, string name, int? numberId, int? outline = null)
    {
        var properties = new StyleParagraphProperties();
        if (numberId is { } number)
        {
            properties.Append(new NumberingProperties(new NumberingId { Val = number }));
        }

        if (outline is { } level)
        {
            properties.Append(new OutlineLevel { Val = level });
        }

        return new Style(new StyleName { Val = name }, new BasedOn { Val = id == "Normal" ? null : "Normal" }, properties)
        {
            Type = StyleValues.Paragraph,
            StyleId = id,
        };
    }

    private static AbstractNum AbstractList(int id, NumberFormatValues format) =>
        new(new Level(new StartNumberingValue { Val = 1 }, new NumberingFormat { Val = format }, new LevelText { Val = "%1." }) { LevelIndex = 0 }) { AbstractNumberId = id };

    private static Paragraph Styled(string style, string text) => Styled(style, new Run(new Text(text)));

    private static Paragraph Styled(string style, params OpenXmlElement[] content) =>
        new([new ParagraphProperties(new ParagraphStyleId { Val = style }), .. content]);

    private static Paragraph Numbered(int numberId, string text) =>
        new(new ParagraphProperties(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = numberId })), new Run(new Text(text)));

    private static Hyperlink Link(MainDocumentPart main, string url)
    {
        var relationship = main.AddHyperlinkRelationship(new Uri(url), isExternal: true);
        return new Hyperlink(new Run(new Text(url))) { Id = relationship.Id };
    }

    /// <summary>A paragraph with an inline picture <paramref name="cx"/> EMUs wide, whose last byte is <paramref name="id"/>.</summary>
    private static Paragraph PictureParagraph(MainDocumentPart main, byte id, long cx, int size = 16)
    {
        var part = main.AddImagePart(ImagePartType.Jpeg);
        var bytes = new byte[size];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[^1] = id;
        using (var stream = new MemoryStream(bytes))
        {
            part.FeedData(stream);
        }

        var relationshipId = main.GetIdOfPart(part);
        var picture = new PIC.Picture(
            new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = 0U, Name = "screenshot.jpeg" }, new PIC.NonVisualPictureDrawingProperties()),
            new PIC.BlipFill(new A.Blip { Embed = relationshipId }, new A.Stretch(new A.FillRectangle())),
            new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = cx, Cy = cx / 2 }), new A.PresetGeometry { Preset = A.ShapeTypeValues.Rectangle }));
        var inline = new DW.Inline(
            new DW.Extent { Cx = cx, Cy = cx / 2 },
            new DW.DocProperties { Id = (uint)id, Name = "Picture " + id, Description = "Screenshot for step" },
            new A.Graphic(new A.GraphicData(picture) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }));
        return new Paragraph(new Run(new Drawing(inline)));
    }
}
