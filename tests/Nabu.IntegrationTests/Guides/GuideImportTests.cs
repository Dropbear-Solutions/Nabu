using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// EXP-10 (ADR 0090): importing a guide exported from Scribe, as a PDF or a Word document, through
/// <c>POST /api/v1/guides/import</c>: the importer owns a new draft with the file's title, description, steps and
/// screenshots, stored like uploaded ones; people who cannot create guides, folders they cannot add to and files that
/// are not Scribe exports are refused.
/// </summary>
public sealed class GuideImportTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_word_export_becomes_a_draft_with_its_title_description_steps_and_screenshots()
    {
        var response = await ImportAsync(GuideFixture.Ed, Docx(), "Order a laptop.docx");

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = body.GetProperty("id").GetGuid();
        response.Headers.Location!.OriginalString.Should().Be($"/api/v1/guides/{id}");
        body.GetProperty("title").GetString().Should().Be("Order a laptop");
        body.GetProperty("stepCount").GetInt32().Should().Be(3);
        body.GetProperty("screenshotsNotImported").GetInt32().Should().Be(0);
        body.GetProperty("editorPath").GetString().Should().Be($"/guides/{id}/edit");

        var guide = await GuideData.QueryAsync(app.Factory, db => db.Guides.AsNoTracking().Include(g => g.Steps).SingleAsync(g => g.Id == id, Ct));
        var ed = await GuideData.QueryAsync(app.Factory, db => db.Users.SingleAsync(u => u.Email == GuideFixture.Ed, Ct));
        guide.OwnerId.Should().Be(ed.Id);
        guide.Status.Should().Be(GuideStatus.Draft);
        guide.DescriptionText.Should().Be("How to order a laptop from the shop.");
        guide.SourceDomain.Should().Be("shop.example.com");
        var steps = guide.Steps.OrderBy(s => s.SortOrder).ToList();
        steps.Select(s => (s.Kind, s.ActionType, s.InstructionText, s.ImageBlobKey is not null)).Should().Equal(
            (StepKind.Step, StepActionType.Navigate, "Navigate to https://shop.example.com/laptops", true),
            (StepKind.Step, StepActionType.Type, "Type \"Laptop\"", false),
            (StepKind.Step, StepActionType.Click, "Click \"Order\"", true));
        steps[0].InstructionHtml.Should().Be("<p>Navigate to <a href=\"https://shop.example.com/laptops\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">https://shop.example.com/laptops</a></p>");
        steps[0].PageUrl.Should().Be("https://shop.example.com/laptops");
        steps[0].ImageBlobKey.Should().StartWith("sha256/").And.EndWith(".webp", "screenshots are stored by their content, re-encoded (ADR 0027)");
        steps[0].ImageWidth.Should().Be(320);
        steps[0].ImageHeight.Should().Be(180);

        // The guide is announced as imported (webhooks, EXT-03), and its renditions are made in the background.
        var events = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking().Where(m => m.Type == "guide.created").Select(m => m.PayloadJson).ToListAsync(Ct));
        events.Should().Contain(e => e.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase) && e.Contains($"\"{GuideSources.Import}\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pdf_export_becomes_a_guide_like_the_word_export_and_an_unreadable_screenshot_is_counted()
    {
        var response = await ImportAsync(GuideFixture.Ed, Pdf(), "Order a laptop.pdf");

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("screenshotsNotImported").GetInt32().Should().Be(1, "the third step's picture is not an image");
        var id = body.GetProperty("id").GetGuid();
        var guide = await GuideData.QueryAsync(app.Factory, db => db.Guides.AsNoTracking().Include(g => g.Steps).SingleAsync(g => g.Id == id, Ct));
        guide.Title.Should().Be("Order a laptop");
        guide.Steps.OrderBy(s => s.SortOrder).Select(s => (s.InstructionText, s.ImageBlobKey is not null)).Should().Equal(
            ("Navigate to https://shop.example.com/laptops", true),
            ("Type \"Laptop\"", false),
            ("Click \"Order\"", false));
    }

    [Fact]
    public async Task Viewers_folders_one_cannot_add_to_and_files_that_are_not_scribe_exports_are_refused()
    {
        (await ImportAsync(GuideFixture.Vic, Docx(), "guide.docx")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var folder = await ImportAsync(GuideFixture.Ed, Docx(), "guide.docx", folderId: Guid.NewGuid().ToString());
        folder.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await folder.Content.ReadAsStringAsync(Ct)).Should().Contain("You cannot add guides to this folder.");

        var text = await ImportAsync(GuideFixture.Ed, "Just some notes"u8.ToArray(), "notes.txt");
        text.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await text.Content.ReadAsStringAsync(Ct)).Should().Contain("Import a PDF or a Word document (.docx) exported from Scribe.");

        var noSteps = await ImportAsync(GuideFixture.Ed, Docx(steps: false), "empty.docx");
        noSteps.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await noSteps.Content.ReadAsStringAsync(Ct)).Should().Contain("No numbered steps were found in the file.");

        var nothing = await ImportAsync(GuideFixture.Ed, [], "empty.pdf");
        nothing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<HttpResponseMessage> ImportAsync(string email, byte[] file, string fileName, string? folderId = null)
    {
        var browser = app.Browser(email);
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(content, "file", fileName);
        if (folderId is not null)
        {
            form.Add(new StringContent(folderId), "folderId");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/guides/import", UriKind.Relative)) { Content = form };
        request.Headers.Add("RequestVerificationToken", await browser.AntiforgeryTokenAsync());
        return await browser.Client.SendAsync(request, Ct);
    }

    /// <summary>A Word document laid out as Scribe's "Export to Microsoft Word" writes it.</summary>
    private static byte[] Docx(bool steps = true)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body());
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                new Style(new StyleName { Val = "heading 1" }) { Type = StyleValues.Paragraph, StyleId = "Heading1" },
                new Style(new StyleName { Val = "List Number" }) { Type = StyleValues.Paragraph, StyleId = "ListNumber" });
            var body = main.Document.Body!;
            body.Append(
                Picture(main, Jpeg(SKColors.Orange, 80, 80), 1_271_016),
                Styled("Heading1", new Run(new Text("Order a laptop"))),
                new Paragraph(new Run(new Text("How to order a laptop from the shop."))));
            if (steps)
            {
                var link = main.AddHyperlinkRelationship(new Uri("https://shop.example.com/laptops"), isExternal: true);
                body.Append(
                    Styled("ListNumber", new Run(new Text("Navigate to ") { Space = SpaceProcessingModeValues.Preserve }), new Hyperlink(new Run(new Text("https://shop.example.com/laptops"))) { Id = link.Id }),
                    Picture(main, Jpeg(SKColors.SteelBlue, 320, 180), 5_486_400),
                    Styled("ListNumber", new Run(new Text("Type \"Laptop\""))),
                    Styled("ListNumber", new Run(new Text("Click \"Order\""))),
                    Picture(main, Jpeg(SKColors.SeaGreen, 320, 180), 5_486_400));
            }

            main.Document.Save();
        }

        return stream.ToArray();
    }

    private static Paragraph Styled(string style, params OpenXmlElement[] content) =>
        new([new ParagraphProperties(new ParagraphStyleId { Val = style }), .. content]);

    private static Paragraph Picture(MainDocumentPart main, byte[] bytes, long cx)
    {
        var part = main.AddImagePart(ImagePartType.Jpeg);
        using (var data = new MemoryStream(bytes))
        {
            part.FeedData(data);
        }

        var picture = new PIC.Picture(
            new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = 0U, Name = "screenshot.jpeg" }, new PIC.NonVisualPictureDrawingProperties()),
            new PIC.BlipFill(new A.Blip { Embed = main.GetIdOfPart(part) }, new A.Stretch(new A.FillRectangle())),
            new PIC.ShapeProperties());
        return new Paragraph(new Run(new Drawing(new DW.Inline(
            new DW.Extent { Cx = cx, Cy = cx / 2 },
            new DW.DocProperties { Id = 1U, Name = "Picture" },
            new A.Graphic(new A.GraphicData(picture) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })))));
    }

    /// <summary>A PDF laid out as Scribe's "Export to PDF" writes it; the third step's picture is not an image.</summary>
    private static byte[] Pdf()
    {
        var builder = new PdfDocumentBuilder();
        var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        var regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);
        page.AddText("Order a laptop", 20, new PdfPoint(50, 765), bold);
        page.AddText("How to order a laptop from the shop.", 12, new PdfPoint(56, 700), regular);
        page.AddText("1", 14, new PdfPoint(75, 640), bold);
        page.AddText("Navigate to https://shop.example.com/laptops", 11, new PdfPoint(104, 641), regular);
        page.AddJpeg(Jpeg(SKColors.SteelBlue, 320, 180), new PdfRectangle(66, 370, 528, 628));
        page.AddText("2", 14, new PdfPoint(75, 330), bold);
        page.AddText("Type \"Laptop\"", 11, new PdfPoint(104, 331), regular);
        page.AddText("3", 14, new PdfPoint(75, 300), bold);
        page.AddText("Click \"Order\"", 11, new PdfPoint(104, 301), regular);

        // A JPEG that says it is 10,000 by 5,000 pixels and holds none: refused before it is decoded.
        page.AddJpeg([0xFF, 0xD8, 0xFF, 0xC0, 0, 17, 8, 0x13, 0x88, 0x27, 0x10, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1, 0xFF, 0xD9], new PdfRectangle(66, 40, 528, 290));
        page.AddText("1", 10, new PdfPoint(539, 26), regular);
        return builder.Build();
    }

    private static byte[] Jpeg(SKColor colour, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(colour);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }
}
