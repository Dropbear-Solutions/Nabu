using Nabu.Core.Guides;
using Nabu.Infrastructure.Imports;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Nabu.UnitTests.Imports;

/// <summary>
/// EXP-10 (ADR 0090): reading a guide from a PDF laid out as Scribe's "Export to PDF" writes it, made here with PdfPig:
/// the title, the description, numbered steps with their screenshots (a JPEG and a PNG), and page numbers.
/// </summary>
public sealed class ScribePdfReaderTests
{
    [Fact]
    public void A_scribe_pdf_export_gives_its_title_description_steps_and_screenshots()
    {
        var guide = Read(ScribePdf()).Guide;

        guide.Title.Should().Be("Order a laptop");
        guide.Description.Select(p => p.Text).Should().Equal("How to order a laptop from the shop.");
        guide.Rows.Select(r => (r.Kind, r.Text.Text, r.Image is not null)).Should().Equal(
            (StepKind.Step, "Navigate to https://shop.example.com/", true),
            (StepKind.Step, "Type \"Laptop\"", false),
            (StepKind.Step, "Click \"Order\"", true));
        guide.Rows[0].Image!.Data.Should().StartWith(new byte[] { 0xFF, 0xD8, 0xFF }, "a JPEG is kept as the file holds it");
        guide.Rows[2].Image!.Data.Should().StartWith(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, "other pictures are decoded to PNG");
    }

    [Fact]
    public void The_title_in_the_files_properties_is_read()
    {
        Read(ScribePdf(title: "Order a laptop (properties)")).PropertiesTitle.Should().Be("Order a laptop (properties)");
    }

    [Fact]
    public void A_pdf_with_more_pages_than_allowed_is_refused()
    {
        using var stream = new MemoryStream(ScribePdf());
        var read = () => ScribePdfReader.Read(stream, maxPages: 1, 1_000_000, 10_000_000, TestContext.Current.CancellationToken);

        read.Should().Throw<ImportFileException>().Which.Problem.Should().Be(ImportFileProblem.TooManyPages);
    }

    [Fact]
    public void Something_that_is_not_a_pdf_cannot_be_read()
    {
        using var stream = new MemoryStream("%PDF-1.7\nnot really a PDF at all"u8.ToArray());
        var read = () => ScribePdfReader.Read(stream, 10, 1_000_000, 10_000_000, TestContext.Current.CancellationToken);

        read.Should().Throw<ImportFileException>().Which.Problem.Should().Be(ImportFileProblem.Unreadable);
    }

    [Fact]
    public void Pictures_larger_than_allowed_are_kept_without_their_data()
    {
        using var stream = new MemoryStream(ScribePdf());
        var guide = ScribePdfReader.Read(stream, 10, maxImageBytes: 10, 10_000_000, TestContext.Current.CancellationToken).Guide;

        guide.Rows.Where(r => r.Image is not null).Should().HaveCount(2).And.OnlyContain(r => r.Image!.Data == null);
    }

    [Theory]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, "Pdf")]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, 0x25, 0x50, 0x44, 0x46, 0x2D }, "Pdf")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 }, "Word")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, "Unknown")]
    [InlineData(new byte[0], "Unknown")]
    public void A_file_is_told_by_its_first_bytes(byte[] bytes, string format) =>
        GuideImportService.FormatOf(bytes).ToString().Should().Be(format);

    private static ImportedDocument Read(byte[] pdf)
    {
        using var stream = new MemoryStream(pdf);
        return ScribePdfReader.Read(stream, 10, 1_000_000, 10_000_000, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Two A4 pages as Scribe lays them out (y counts up from the foot of the page): the title in 20 points, the
    /// description in 12, steps as a number in 14 and text in 11, screenshots under their steps, a logo in the corner
    /// and a page number at the foot of each page.
    /// </summary>
    private static byte[] ScribePdf(string? title = null)
    {
        var builder = new PdfDocumentBuilder();
        if (title is not null)
        {
            builder.DocumentInformation.Title = title;
        }

        var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        var regular = builder.AddStandard14Font(Standard14Font.Helvetica);

        var first = builder.AddPage(595, 842);
        first.AddText("Order a laptop", 20, new PdfPoint(50, 765), bold);
        first.AddPng(Picture(SKEncodedImageFormat.Png, SKColors.Orange), new PdfRectangle(450, 700, 532, 780));
        first.AddText("How to order a laptop from the shop.", 12, new PdfPoint(56, 670), regular);
        first.AddText("1", 14, new PdfPoint(75, 600), bold);
        first.AddText("Navigate to https://shop.example.com/", 11, new PdfPoint(104, 601), regular);
        first.AddJpeg(Picture(SKEncodedImageFormat.Jpeg, SKColors.SteelBlue), new PdfRectangle(66, 330, 528, 588));
        first.AddText("2", 14, new PdfPoint(75, 250), bold);
        first.AddText("Type \"Laptop\"", 11, new PdfPoint(104, 251), regular);
        first.AddText("1", 10, new PdfPoint(539, 26), regular);

        var second = builder.AddPage(595, 842);
        second.AddText("3", 14, new PdfPoint(75, 760), bold);
        second.AddText("Click \"Order\"", 11, new PdfPoint(104, 761), regular);
        second.AddPng(Picture(SKEncodedImageFormat.Png, SKColors.SeaGreen), new PdfRectangle(66, 480, 528, 738));
        second.AddText("2", 10, new PdfPoint(539, 26), regular);
        return builder.Build();
    }

    private static byte[] Picture(SKEncodedImageFormat format, SKColor colour)
    {
        using var bitmap = new SKBitmap(160, 90);
        bitmap.Erase(colour);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }
}
