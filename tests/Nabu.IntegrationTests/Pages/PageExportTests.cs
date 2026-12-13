using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Exports;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// ADR 0074: a page is exported as PDF, Word, HTML or Markdown by the guides' export job, exporters, print view and
/// branding: its blocks as they are, and each guide on it as its steps, numbered from 1, with their flattened
/// screenshots (PRV-02), but only the guides the person exporting can read in Nabu. PAG-04: every format starts with
/// the page's table of contents. Exports of a page belong to the person who asked for them, as a guide's do.
/// </summary>
public sealed partial class PageExportTests(PageFixture app) : IClassFixture<PageFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    private TestBrowser Vic => app.Browser(GuideFixture.Vic);

    [Fact]
    public async Task A_page_exports_as_html_with_its_blocks_and_the_guides_its_reader_can_read()
    {
        var id = await BinderAsync("Expenses binder");

        var (export, download, file) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Html"));

        (export.PageId, export.GuideId, export.FileName).Should().Be((id, (Guid?)null, "Expenses binder.html"));
        download.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        download.Headers.GetValues("Content-Security-Policy").Single().Should().Be("default-src 'none'; sandbox");
        var html = Encoding.UTF8.GetString(file);
        var (before, details) = await HeadingIdsAsync(id);
        html.Should().StartWith("<!doctype html>")
            .And.Contain("<h1>Expenses binder</h1>")
            .And.Contain($"<h2 id=\"h-{before:N}\">Before you start</h2>")
            .And.Contain("<div class=\"content\"><p>Read this <strong>first</strong>.</p></div>")
            .And.Contain("<div class=\"callout callout-warning\" role=\"note\">")
            .And.Contain($"<h3 id=\"h-{details:N}\">Details</h3>")
            .And.Contain("<hr>")
            .And.Contain("<h2 id=\"g1-guide-title\">How to file an expense</h2>\n<ol class=\"steps\">\n<li class=\"step\" id=\"g1-step-1\">")
            .And.Contain("Click New expense")
            .And.Contain("The guide shown here is not available to you.")
            .And.NotContain("Run the payroll", "Vic cannot read the payroll guide in Nabu, so nothing of it is exported")
            .And.Contain("alt=\"The expenses form\"")
            .And.Contain("Video: The form, start to end<br><a href=\"https://www.youtube.com/watch?v=dQw4w9WgXcQ\">")
            .And.Contain("Attached file: policy.txt. Download it from the page in Nabu.")
            .And.Contain("<p class=\"nabu-credit\">Made with Nabu</p></footer>", "BRD-04 (ADR 0080): pages say it as guides do")
            .And.NotContain("<script");
        // PAG-04: the table of contents follows the title, its links to the headings' ids; not the guide Vic cannot read.
        html.Should().Contain("</header>\n<nav class=\"contents\" aria-labelledby=\"contents-title\">\n<h2 id=\"contents-title\">Contents</h2>\n<ol>\n"
            + $"<li><a href=\"#h-{before:N}\">Before you start</a></li>\n<li class=\"sub\"><a href=\"#h-{details:N}\">Details</a></li>\n"
            + "<li><a href=\"#g1-guide-title\">How to file an expense</a></li>\n</ol>\n</nav>\n");
        var sources = ImageSource().Matches(html).Select(m => m.Groups[1].Value).ToList();
        sources.Should().HaveCount(2, "the guide's screenshot and the page's image").And.OnlyContain(s => s.StartsWith("data:image/webp;base64,", StringComparison.Ordinal));
        GuideData.SecretDetail(Convert.FromBase64String(sources[0]["data:image/webp;base64,".Length..])).Should().BeLessThan(10, "the blurred region is destroyed (PRV-02)");

        // Ed can read the payroll guide, so his export has it, its steps numbered from 1 again.
        var (_, _, his) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestPageExportAsync(id, "Html"));
        var edHtml = Encoding.UTF8.GetString(his);
        edHtml.Should().Contain("<h2 id=\"g2-guide-title\">Run the payroll</h2>\n<ol class=\"steps\">\n<li class=\"step\" id=\"g2-step-1\">").And.NotContain("not available to you")
            .And.Contain("<li><a href=\"#g2-guide-title\">Run the payroll</a></li>");
        var requested = (await app.Factory.EventsAsync("export.requested")).Select(e => JsonDocument.Parse(e).RootElement)
            .Where(e => e.TryGetProperty("pageId", out var page) && page.GetGuid() == id).ToList();
        requested.Should().HaveCount(2).And.OnlyContain(e => e.GetProperty("format").GetString() == "Html");
        requested.Select(e => e.TryGetProperty("guideId", out var guide) && guide.ValueKind != JsonValueKind.Null).Should().AllBeEquivalentTo(false);
    }

    [Fact]
    public async Task A_page_exports_as_a_valid_word_document_and_a_pdf()
    {
        var id = await BinderAsync("Travel binder");

        var (before, details) = await HeadingIdsAsync(id);
        var (export, download, docx) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Word"));
        export.FileName.Should().Be("Travel binder.docx");
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        using (var word = WordprocessingDocument.Open(new MemoryStream(docx), isEditable: false))
        {
            new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2019).Validate(word, Ct).Select(e => e.Description).Should().BeEmpty();
            var body = word.MainDocumentPart!.Document!.Body!;
            body.InnerText.Should().Contain("Travel binder").And.Contain("Read this first.").And.Contain("Never pay twice.").And.Contain("Click New expense")
                .And.Contain("The guide shown here is not available to you.").And.NotContain("Run the payroll");
            var headings = body.Elements<Paragraph>().Where(p => p.ParagraphProperties?.ParagraphStyleId?.Val?.Value is "Heading1" or "Heading2")
                .Select(p => (p.ParagraphProperties!.ParagraphStyleId!.Val!.Value, p.InnerText)).ToList();
            headings.Should().Equal(("Heading1", "Contents"), ("Heading1", "Before you start"), ("Heading2", "Details"), ("Heading1", "How to file an expense"));

            // PAG-04: the contents are links to bookmarks on the headings, in the order of the page.
            body.Descendants<Hyperlink>().Where(h => h.Anchor is not null).Select(h => (h.Anchor!.Value, h.InnerText))
                .Should().Equal(($"h_{before:N}", "Before you start"), ($"h_{details:N}", "Details"), ("g1_guide_title", "How to file an expense"));
            body.Descendants<BookmarkStart>().Select(b => (b.Name!.Value, b.Parent!.InnerText))
                .Should().Equal(($"h_{before:N}", "Before you start"), ($"h_{details:N}", "Details"), ("g1_guide_title", "How to file an expense"));
            body.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>().Select(d => d.Description!.Value)
                .Should().Equal("Screenshot of step 1: Click New expense", "The expenses form");
            word.MainDocumentPart.ImageParts.Should().HaveCount(2).And.OnlyContain(p => p.ContentType == "image/png");
            word.MainDocumentPart.FooterParts.Single().Footer!.InnerText.Should().EndWith("Made with Nabu", "BRD-04 (ADR 0080)");
        }

        var (pdfExport, _, pdf) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Pdf"));
        pdfExport.FileName.Should().Be("Travel binder.pdf");
        Exports.PdfText(pdf).Should().Contain("Travel binder").And.Contain("Contents").And.Contain("Before you start").And.Contain("Click New expense")
            .And.Contain("Never pay twice.").And.NotContain("Run the payroll").And.Contain("Made with Nabu");
        Exports.PdfImages(pdf).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_page_exports_as_markdown_with_its_contents_blocks_images_and_the_guides_its_reader_can_read()
    {
        var id = await BinderAsync("Markdown binder");

        var (export, download, file) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Markdown"));

        (export.PageId, export.FileName).Should().Be((id, "Markdown binder (Markdown).zip"));
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        var zip = Exports.ZipEntries(file).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        zip.Keys.Should().BeEquivalentTo(["page.md", "images/image-001.png", "images/g1-step-001.png"], "the page's image and the screenshot of the guide Vic reads, as PNG");
        zip.Where(e => e.Key.EndsWith(".png", StringComparison.Ordinal)).Select(e => Convert.ToHexString(e.Value, 0, 8)).Should().AllBe("89504E470D0A1A0A");
        var markdown = Encoding.UTF8.GetString(zip["page.md"]);
        markdown.Should().StartWith("# Markdown binder\n\n")
            .And.Contain("## Contents\n\n- Before you start\n  - Details\n- How to file an expense\n\n## Before you start\n\nRead this **first**.\n\n> **Warning:** Never pay twice.\n\n### Details\n\n---\n\n## How to file an expense\n\n")
            .And.Contain("### Step 1\n\n")
            .And.Contain("Click New expense")
            .And.Contain("](images/g1-step-001.png)")
            .And.Contain("The guide shown here is not available to you.")
            .And.NotContain("Run the payroll", "Vic cannot read the payroll guide in Nabu, so nothing of it is exported")
            .And.Contain("![The expenses form](images/image-001.png)")
            .And.Contain("Video: The form, start to end\\\n[https://www.youtube.com/watch?v=dQw4w9WgXcQ](https://www.youtube.com/watch?v=dQw4w9WgXcQ)")
            .And.Contain("Attached file: policy.txt. Download it from the page in Nabu.")
            .And.NotContain("Made with Nabu", "a Markdown export has no branding, as a guide's has none")
            .And.NotContain("<");

        // Ed reads the payroll guide: his export has it, its steps under its own title.
        var (_, _, his) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestPageExportAsync(id, "Markdown"));
        var edZip = Exports.ZipEntries(his).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        Encoding.UTF8.GetString(edZip["page.md"]).Should().Contain("- Run the payroll\n").And.Contain("## Run the payroll\n\n").And.NotContain("not available to you");
        edZip.Keys.Should().Contain("images/g2-step-001.png");
    }

    [Fact]
    public async Task Only_readers_of_the_page_export_it_in_the_formats_pages_have_and_each_export_is_its_requesters()
    {
        var id = (await Ed.CreatePageAsync("Formats", app.Handbook.Id)).Id();

        (await Vic.RequestPageExportAsync(app.Page.Id, "Html")).StatusCode.Should().Be(HttpStatusCode.NotFound, "Ed's own page is not Vic's to read");
        (await app.Browser(GuideFixture.Mallory).RequestPageExportAsync(id, "Html")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        // ADR 0074 (amended 2026-12-10): the Nabu guide file holds one guide, so a page is not exported as one.
        var refused = await Vic.RequestPageExportAsync(id, "Native");
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString().Should().Be(ExportService.ChoosePageFormat);

        var accepted = await Vic.RequestPageExportAsync(id, "Word");
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var queued = (await accepted.Content.ReadFromJsonAsync<ExportDto>(Ct))!;
        await app.Factory.RunJobsAsync();
        (await Vic.GetAsync($"{Exports.PagePath(id)}/{queued.Id}/file")).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var person in new[] { GuideFixture.Ed, GuideFixture.Eve })
        {
            (await app.Browser(person).GetAsync($"{Exports.PagePath(id)}/{queued.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, person);
            (await app.Browser(person).GetAsync($"{Exports.PagePath(id)}/{queued.Id}/file")).StatusCode.Should().Be(HttpStatusCode.NotFound, person);
        }

        (await Vic.GetAsync($"{Exports.Path(id)}/{queued.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "an export of a page is not reached as a guide's");

        // The page's viewer offers the formats pages have, and loads the guides' export script.
        var viewer = await Vic.OpenAsync($"/pages/{id}");
        viewer.QuerySelector("#export-menu")!.GetAttribute("data-url").Should().Be($"/api/v1/pages/{id}");
        viewer.QuerySelectorAll("[data-export-format]").Select(b => b.GetAttribute("data-export-format")).Should().Equal("Pdf", "Word", "Html", "Markdown");
        viewer.QuerySelectorAll("script[src]").Select(s => s.GetAttribute("src")!).Should().Contain(s => s.StartsWith("/js/pages/export.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Someone_who_loses_access_gets_nothing_and_deleting_the_page_forever_deletes_its_exports()
    {
        var olive = app.Browser(GuideFixture.Olive);
        var id = (await olive.CreatePageAsync("Payroll calendar", app.Payroll.Id)).Id();
        await olive.AddBlockAsync(id, "Text", new { html = "<p>Pay day is the 25th.</p>" });
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{vic}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);

        var accepted = await Vic.RequestPageExportAsync(id, "Html");
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var lost = (await accepted.Content.ReadFromJsonAsync<ExportDto>(Ct))!;
        (await olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/access/users/{vic}", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();

        var row = await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.AsNoTracking().SingleAsync(e => e.Id == lost.Id, Ct));
        (row.Status, row.FailureReason, row.BlobKey).Should().Be((ExportStatus.Failed, ExportGuideJobHandler.NoPageAccess, (string?)null));
        (await Vic.GetAsync($"{Exports.PagePath(id)}/{lost.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var (done, _, file) = await Exports.ExportAsync(app.Factory, olive.Client, () => olive.RequestPageExportAsync(id, "Html"));
        Encoding.UTF8.GetString(file).Should().Contain("Pay day is the 25th.");
        var key = (await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.AsNoTracking().SingleAsync(e => e.Id == done.Id, Ct))).BlobKey!;
        var blobs = app.Factory.Services.GetRequiredService<IBlobStore>();
        (await blobs.ExistsAsync(key, Ct)).Should().BeTrue();

        (await olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = await GuideData.QueryAsync(app.Factory, db => db.TrashEntries.Where(e => e.ItemType == ItemType.Page && e.ItemId == id).Select(e => e.Id).SingleAsync(Ct));
        var oliveId = await app.Factory.UserIdAsync(GuideFixture.Olive);
        (await app.Factory.WithTrashAsync(t => t.DeleteForeverAsync(oliveId, entry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.AnyAsync(e => e.PageId == id, Ct))).Should().BeFalse();
        (await blobs.ExistsAsync(key, Ct)).Should().BeFalse("an export belongs to its page alone");
    }

    [Fact]
    public async Task A_page_export_opens_only_while_its_requester_can_read_every_guide_in_it_WP_1_1()
    {
        var olive = app.Browser(GuideFixture.Olive);
        var closing = await app.Factory.CreateGuideAsync(GuideFixture.Olive, "Close the month", app.Payroll.Id);
        var id = (await olive.CreatePageAsync("Month end", app.Handbook.Id)).Id();
        await olive.AddBlockAsync(id, "Guide", new { guideId = closing.Id });
        await olive.AddBlockAsync(id, "Guide", new { guideId = app.PayrollGuide.Id });
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{closing.Id}/access/users/{vic}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);

        var (export, _, file) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Html"));
        Encoding.UTF8.GetString(file).Should().Contain("Close the month").And.NotContain("Run the payroll");
        (await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.AsNoTracking().SingleAsync(e => e.Id == export.Id, Ct))).EmbeddedGuides
            .Should().Equal([closing.Id], "only the guide whose steps went into the file counts");

        // Vic still reads the page, but no longer the guide whose steps are in the file: the file is not served.
        var download = $"{Exports.PagePath(id)}/{export.Id}/file";
        (await olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{closing.Id}/access/users/{vic}", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Vic.GetAsync($"/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Vic.GetAsync(download)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{closing.Id}/access/users/{vic}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Vic.GetAsync(download)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Moving the guide to the trash takes it out of reach too.
        (await olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{closing.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Vic.GetAsync(download)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>The ids of the binder's two headings, in order: "Before you start" and "Details".</summary>
    private async Task<(Guid Before, Guid Details)> HeadingIdsAsync(Guid pageId)
    {
        var headings = (await Ed.GetPageAsync(pageId)).GetProperty("blocks").EnumerateArray()
            .Where(b => b.GetProperty("kind").GetString() == "Heading").Select(b => b.Id()).ToList();
        return (headings[0], headings[1]);
    }

    /// <summary>
    /// A page in the shared Handbook folder with a block of every kind: Vic (a Viewer) reads it and the expenses guide,
    /// but not the payroll guide on it.
    /// </summary>
    private async Task<Guid> BinderAsync(string title)
    {
        var id = (await Ed.CreatePageAsync(title, app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(id, "Heading", new { text = "Before you start" });
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>Read this <strong>first</strong>.</p>" });
        await Ed.AddBlockAsync(id, "Callout", new { html = "<p>Never pay twice.</p>", calloutStyle = "Warning" });
        await Ed.AddBlockAsync(id, "Heading", new { text = "Details", level = 3 });
        await Ed.AddBlockAsync(id, "Divider");
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.Guide.Id });
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.PayrollGuide.Id });
        await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image", new { text = "The expenses form" }), GuideData.Screenshot(unique: true), "form.png", "image/png");
        await Ed.AddBlockAsync(id, "Video", new { videoUrl = "https://youtu.be/dQw4w9WgXcQ", text = "The form, start to end" });
        await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "File"), "Policy"u8.ToArray(), "policy.txt", "text/plain");
        return id;
    }

    [GeneratedRegex("<img[^>]* src=\"([^\"]*)\"")]
    private static partial Regex ImageSource();
}
