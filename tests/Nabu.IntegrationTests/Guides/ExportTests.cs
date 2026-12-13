using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Common;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Exports;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Recordings;
using SkiaSharp;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// EXP-01 to EXP-04 and EXP-09, acceptance criterion 10: anyone who can view a guide exports it as PDF, Word, HTML,
/// Markdown or the Nabu guide file; every export holds only the flattened images, with blurred regions destroyed
/// (PRV-02); an export belongs to the person who asked for it; progress is pushed over SignalR; files expire after a
/// day. BRD-02 (ADR 0061): a workspace's logo, colour and footer text brand its PDF, Word and HTML exports.
/// </summary>
public sealed partial class ExportTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    [Fact]
    public async Task Markdown_export_is_a_zip_of_the_guide_and_its_flattened_images()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var (export, download, file) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(app.Guide.Id, "Markdown"));

        export.FileName.Should().Be("How to file an expense (Markdown).zip");
        export.Progress.Should().Be(100);
        export.ExpiresUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(1), TimeSpan.FromMinutes(5));
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        download.Content.Headers.ContentDisposition.FileNameStar.Should().Be("How to file an expense (Markdown).zip");
        download.Headers.CacheControl!.NoStore.Should().BeTrue();

        var entries = Exports.ZipEntries(file);
        entries.Select(e => e.Key).Should().Equal("guide.md", "images/step-001.png");
        var (owner, updated) = await OwnerAndUpdatedAsync(app.Guide.Id);

        // L10N-06 (ADR 0080): the day it was changed, in the culture of Vic's profile (and UTC, Vic's time zone).
        var culture = await GuideData.QueryAsync(app.Factory, db => db.Users.Where(u => u.Email == GuideFixture.Vic).Select(u => u.Culture).SingleAsync(TestContext.Current.CancellationToken));
        string updatedOn;
        using (Nabu.Infrastructure.Localization.CultureScope.For(culture))
        {
            updatedOn = LocalDates.Medium(updated);
        }

        Encoding.UTF8.GetString(entries[0].Value).Should().Be(
            $"""
            # How to file an expense

            *2 steps · by {owner} · updated {updatedOn} · recorded on expenses.example.com*

            ## Step 1

            Click **New expense**

            ![Screenshot of step 1: Click New expense](images/step-001.png)

            ## Step 2

            Wait for the receipt to upload.

            """.Replace("\r\n", "\n", StringComparison.Ordinal));
        AssertBlurred(entries[1].Value);
    }

    [Fact]
    public async Task L10N06_exports_and_the_print_view_give_dates_in_the_requesters_culture_and_time_zone_ADR_0080()
    {
        const string dora = "dora@dates.example";
        await app.Factory.CreateOwnerOfNewWorkspaceAsync(dora, "Dates");
        var guide = await app.Factory.CreateGuideAsync(dora, "A dated guide");

        // Changed late in the UTC day: in Auckland it is the next day already.
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.Guides.Where(g => g.Id == guide.Id).ExecuteUpdateAsync(g => g.SetProperty(x => x.UpdatedUtc, new DateTime(2026, 12, 5, 16, 30, 0, DateTimeKind.Utc)), TestContext.Current.CancellationToken);
            await db.Users.Where(u => u.Email == dora).ExecuteUpdateAsync(u => u.SetProperty(x => x.Culture, "de-DE").SetProperty(x => x.TimeZone, "Pacific/Auckland"), TestContext.Current.CancellationToken);
        });
        using var browser = new TestBrowser(app.Factory);
        await browser.SignInAsync(dora);

        foreach (var format in new[] { "Markdown", "Html" })
        {
            var (_, _, file) = await Exports.ExportAsync(app.Factory, browser.Client, () => browser.RequestExportAsync(guide.Id, format));
            var text = format == "Markdown" ? Encoding.UTF8.GetString(Exports.ZipEntries(file)[0].Value) : Encoding.UTF8.GetString(file);
            text.Should().Contain("updated 6. Dez. 2026 · recorded on expenses.example.com", format);
        }

        (await browser.OpenAsync($"/guides/{guide.Id}/print")).QuerySelector("p.details")!.TextContent
            .Should().Contain("updated 6. Dez. 2026", "SHR-10: the print view is the reader's");
    }

    [Fact]
    public async Task The_nabu_guide_file_is_documented_json_with_flattened_images_and_no_editing_layers()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var (export, download, file) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(app.Guide.Id, "Native"));

        export.FileName.Should().Be("How to file an expense.nabu.zip");
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        var entries = Exports.ZipEntries(file);
        entries.Select(e => e.Key).Should().Equal("guide.json", "images/step-001.png");
        var json = Encoding.UTF8.GetString(entries[0].Value);
        json.Should().NotContainAny("blur", "Blur", "viewJson", "highlight", "crop", app.Guide.ImageKey);

        var root = JsonDocument.Parse(json).RootElement;
        root.GetProperty("format").GetString().Should().Be("nabu.guide");
        root.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        root.GetProperty("generator").GetString().Should().StartWith("Nabu ");
        root.GetProperty("exportedUtc").GetString().Should().EndWith("Z");
        var guide = root.GetProperty("guide");
        guide.GetProperty("id").GetGuid().Should().Be(app.Guide.Id);
        guide.GetProperty("title").GetString().Should().Be("How to file an expense");
        guide.GetProperty("status").GetString().Should().Be("draft");
        guide.GetProperty("sourceDomain").GetString().Should().Be("expenses.example.com");
        guide.GetProperty("createdUtc").GetString().Should().EndWith("Z");
        var steps = guide.GetProperty("steps").EnumerateArray().ToList();
        steps.Should().HaveCount(2);
        steps[0].GetProperty("id").GetGuid().Should().Be(app.Guide.ImageStepId);
        steps[0].GetProperty("number").GetInt32().Should().Be(1);
        steps[0].GetProperty("action").GetString().Should().Be("click");
        steps[0].GetProperty("instructionHtml").GetString().Should().Be("<p>Click <strong>New expense</strong></p>");
        steps[0].GetProperty("instructionText").GetString().Should().Be("Click New expense");
        steps[0].GetProperty("pageUrl").GetString().Should().Be("https://expenses.example.com/");
        var image = steps[0].GetProperty("image");
        image.GetProperty("path").GetString().Should().Be("images/step-001.png");
        image.GetProperty("mediaType").GetString().Should().Be("image/png");
        image.GetProperty("width").GetInt32().Should().Be(GuideData.ImageWidth);
        image.GetProperty("height").GetInt32().Should().Be(GuideData.ImageHeight);
        steps[1].GetProperty("action").GetString().Should().Be("manual");
        steps[1].TryGetProperty("image", out _).Should().BeFalse("a text-only step has no image");
        AssertBlurred(entries[1].Value);
    }

    [Fact]
    public async Task Pdf_export_prints_the_guide_with_the_blur_burnt_into_its_image()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var (export, download, file) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(app.Guide.Id, "Pdf"));

        export.FileName.Should().Be("How to file an expense.pdf");
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        file.AsSpan().StartsWith("%PDF-"u8).Should().BeTrue();
        var text = Exports.PdfText(file);
        text.Should().Contain("How to file an expense")
            .And.Contain("Click New expense")
            .And.Contain("Wait for the receipt to upload.")
            .And.Contain("1 / 1", "every page has a footer with its number");
        var images = Exports.PdfImages(file);
        images.Should().ContainSingle();
        using (var bitmap = SKBitmap.Decode(images[0]))
        {
            bitmap.Width.Should().Be(GuideData.ImageWidth);
            bitmap.Height.Should().Be(GuideData.ImageHeight);
        }

        AssertBlurred(images[0]);
    }

    [Fact]
    public async Task Word_export_is_a_valid_document_of_the_guide_with_its_flattened_screenshot()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var (export, download, file) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(app.Guide.Id, "Word"));

        export.FileName.Should().Be("How to file an expense.docx");
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        using var word = WordprocessingDocument.Open(new MemoryStream(file), isEditable: false);
        new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2019).Validate(word, TestContext.Current.CancellationToken)
            .Select(e => e.Description).Should().BeEmpty();
        var text = word.MainDocumentPart!.Document!.Body!.InnerText;
        text.Should().Contain("How to file an expense").And.Contain("Click New expense").And.Contain("Wait for the receipt to upload.");
        var image = word.MainDocumentPart.ImageParts.Should().ContainSingle().Subject;
        image.ContentType.Should().Be("image/png");
        using var png = new MemoryStream();
        await using (var stream = image.GetStream())
        {
            await stream.CopyToAsync(png, TestContext.Current.CancellationToken);
        }

        AssertBlurred(png.ToArray());
    }

    [Fact]
    public async Task Html_export_is_one_page_that_holds_its_flattened_screenshot_and_runs_nothing()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var (export, download, file) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(app.Guide.Id, "Html"));

        export.FileName.Should().Be("How to file an expense.html");
        download.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment", "an export is a download, never a page of this site");
        download.Headers.GetValues("Content-Security-Policy").Single().Should().Be("default-src 'none'; sandbox");
        download.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        var html = Encoding.UTF8.GetString(file);
        html.Should().StartWith("<!doctype html>")
            .And.Contain("<h1>How to file an expense</h1>")
            .And.Contain("content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'\"")
            .And.NotContain("<script");
        var sources = ImageSource().Matches(html).Select(m => m.Groups[1].Value).ToList();
        sources.Should().ContainSingle().Which.Should().StartWith("data:image/webp;base64,", "the flattened image is kept as it is stored");
        AssertBlurred(Convert.FromBase64String(sources[0]["data:image/webp;base64,".Length..]));
    }

    [Fact]
    public async Task A_workspaces_logo_colour_and_footer_text_brand_its_pdf_word_and_html_exports_but_not_markdown()
    {
        var mallory = app.Browser(GuideFixture.Mallory);
        await mallory.OpenAsync("/w/globex/settings");
        await mallory.SubmitAsync("form[action*='handler=Logo']", file: ("logo", "logo.png", TestImages.Png(300, 100, SkiaSharp.SKColors.Purple), "image/png"));
        await mallory.OpenAsync("/w/globex/settings");
        await mallory.SubmitAsync("#branding-form", new Dictionary<string, string?> { ["BrandColour"] = "#8a2be2", ["ExportFooter"] = "Globex Corp. Internal use only." });
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Mallory, "Ordering toner");

        var (_, _, pdf) = await Exports.ExportAsync(app.Factory, mallory.Client, () => mallory.RequestExportAsync(guide.Id, "Pdf"));
        Exports.PdfText(pdf).Should().Contain("Globex Corp. Internal use only.").And.Contain("Made with Nabu", "BRD-04 (ADR 0080): the credit is on by default");
        var images = Exports.PdfImages(pdf);
        images.Should().HaveCount(2, "the logo heads the guide");
        using (var logo = SkiaSharp.SKBitmap.Decode(images[0]))
        {
            (logo.Width, logo.Height).Should().Be((300, 100));
            var pixel = logo.GetPixel(150, 50);
            new[] { pixel.Red, pixel.Green, pixel.Blue }.Should().Equal([0x80, 0x00, 0x80], (a, b) => Math.Abs(a - b) <= 4, "the logo is stored as a WebP close to what was uploaded");
        }

        var (_, _, docx) = await Exports.ExportAsync(app.Factory, mallory.Client, () => mallory.RequestExportAsync(guide.Id, "Word"));
        using (var word = WordprocessingDocument.Open(new MemoryStream(docx), isEditable: false))
        {
            var main = word.MainDocumentPart!;
            main.Document!.Body!.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>().Select(d => d.Description!.Value)
                .Should().Equal("Globex", "Screenshot of step 1: Click New expense");
            main.FooterParts.Single().Footer!.InnerText.Should().StartWith("Globex Corp. Internal use only.").And.EndWith("Made with Nabu");
            main.StyleDefinitionsPart!.Styles!.InnerXml.Should().Contain("w:color=\"8A2BE2\"");
        }

        var (_, _, page) = await Exports.ExportAsync(app.Factory, mallory.Client, () => mallory.RequestExportAsync(guide.Id, "Html"));
        var html = Encoding.UTF8.GetString(page);
        html.Should().Contain(":root { --accent: #8a2be2; --on-accent: #ffffff; }")
            .And.Contain("<img class=\"logo\" src=\"data:image/png;base64,")
            .And.Contain("alt=\"Globex\"")
            .And.Contain("<footer class=\"brand-footer\"><p>Globex Corp. Internal use only.</p><p class=\"nabu-credit\">Made with Nabu</p></footer>");

        var (_, _, markdown) = await Exports.ExportAsync(app.Factory, mallory.Client, () => mallory.RequestExportAsync(guide.Id, "Markdown"));
        Exports.ZipEntries(markdown).Select(e => e.Key).Should().Equal("guide.md", "images/step-001.png");
        Exports.ReadableText(markdown).Should().NotContain("Globex Corp.", "Markdown carries the content alone").And.NotContain("Made with Nabu");

        // BRD-04 (ADR 0080): turned off, as for shared guides, no export says it.
        await mallory.OpenAsync("/w/globex/settings");
        await mallory.SubmitAsync("#branding-form", new Dictionary<string, string?> { ["BrandColour"] = "#8a2be2", ["ExportFooter"] = "Globex Corp. Internal use only.", ["ShowNabuCredit"] = "false" });
        (_, _, pdf) = await Exports.ExportAsync(app.Factory, mallory.Client, () => mallory.RequestExportAsync(guide.Id, "Pdf"));
        Exports.PdfText(pdf).Should().Contain("Globex Corp. Internal use only.").And.NotContain("Made with Nabu");
        (_, _, docx) = await Exports.ExportAsync(app.Factory, mallory.Client, () => mallory.RequestExportAsync(guide.Id, "Word"));
        using (var word = WordprocessingDocument.Open(new MemoryStream(docx), isEditable: false))
        {
            word.MainDocumentPart!.FooterParts.Single().Footer!.InnerText.Should().NotContain("Made with Nabu");
        }

        (_, _, page) = await Exports.ExportAsync(app.Factory, mallory.Client, () => mallory.RequestExportAsync(guide.Id, "Html"));
        Encoding.UTF8.GetString(page).Should().Contain("<footer class=\"brand-footer\"><p>Globex Corp. Internal use only.</p></footer>").And.NotContain("Made with Nabu");
    }

    [Fact]
    public async Task An_export_answers_404_to_everyone_but_the_person_who_asked_for_it()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var (export, _, _) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(app.Guide.Id, "Markdown"));
        var status = $"{Exports.Path(app.Guide.Id)}/{export.Id}";

        // Eve can open and export the guide herself, but Vic's export is not hers. Neither is it Ed's, the owner's.
        foreach (var person in new[] { GuideFixture.Eve, GuideFixture.Ed, GuideFixture.Ada, GuideFixture.Mallory })
        {
            (await app.Browser(person).GetAsync(status)).StatusCode.Should().Be(HttpStatusCode.NotFound, person);
            (await app.Browser(person).GetAsync(status + "/file")).StatusCode.Should().Be(HttpStatusCode.NotFound, person);
        }

        // The export cannot be reached through another guide's address either.
        var other = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Another guide");
        await app.Factory.ShareAsync(other.Id, GuideFixture.Vic, SharePermission.View);
        (await vic.GetAsync($"{Exports.Path(other.Id)}/{export.Id}/file")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var bearer = await app.BearerAsync(GuideFixture.Vic);
        (await bearer.GetAsync(new Uri(status + "/file", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await vic.GetAsync(status + "/file")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Someone_who_loses_access_gets_nothing_from_an_export_they_asked_for()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Guide Vic will lose");
        await app.Factory.ShareAsync(guide.Id, GuideFixture.Vic, SharePermission.View);
        var vic = app.Browser(GuideFixture.Vic);
        var (done, _, _) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(guide.Id, "Markdown"));
        var queued = await (await vic.RequestExportAsync(guide.Id, "Native")).Content.ReadFromJsonAsync<ExportDto>(TestContext.Current.CancellationToken);

        await app.Factory.UnshareAsync(guide.Id, GuideFixture.Vic);
        await app.Factory.RunJobsAsync();

        (await vic.GetAsync($"{Exports.Path(guide.Id)}/{done.Id}/file")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await vic.GetAsync($"{Exports.Path(guide.Id)}/{queued!.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var failed = await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.AsNoTracking().SingleAsync(e => e.Id == queued.Id, TestContext.Current.CancellationToken));
        failed.Status.Should().Be(ExportStatus.Failed, "the job checks the requester's access again");
        failed.FailureReason.Should().Be("You can no longer open this guide.");
        failed.BlobKey.Should().BeNull();
    }

    [Fact]
    public async Task People_without_access_cannot_export_and_a_format_is_required()
    {
        (await app.Browser(GuideFixture.Nia).RequestExportAsync(app.Guide.Id, "Pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Browser(GuideFixture.Mallory).RequestExportAsync(app.Guide.Id, "Pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var vic = app.Browser(GuideFixture.Vic);
        var missing = await vic.SendJsonAsync(HttpMethod.Post, Exports.Path(app.Guide.Id), new { });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("title").GetString()
            .Should().Be(ExportService.ChooseFormat);
        (await vic.RequestExportAsync(app.Guide.Id, "Docx")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await vic.SendJsonAsync(HttpMethod.Post, Exports.Path(app.Guide.Id), new { format = 7 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await vic.SendJsonAsync(HttpMethod.Post, Exports.Path(app.Guide.Id), new { format = "Markdown" }, antiforgery: false)).StatusCode
            .Should().Be(HttpStatusCode.BadRequest, "cookie-authenticated API calls need the antiforgery header");
    }

    [Fact]
    public async Task One_person_can_have_only_a_few_exports_in_progress()
    {
        var ada = app.Browser(GuideFixture.Ada);
        for (var i = 0; i < 5; i++)
        {
            (await ada.RequestExportAsync(app.Guide.Id, "Markdown")).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        var refused = await ada.RequestExportAsync(app.Guide.Id, "Markdown");
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("title").GetString()
            .Should().Be("You already have 5 exports in progress. Wait for one to finish, then try again.");
        (await app.Browser(GuideFixture.Vic).RequestExportAsync(app.Guide.Id, "Markdown")).StatusCode.Should().Be(HttpStatusCode.Accepted, "the limit is per person");

        await app.Factory.RunJobsAsync();
        (await ada.RequestExportAsync(app.Guide.Id, "Markdown")).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
    }

    [Fact]
    public async Task Exports_expire_after_a_day_and_their_files_are_deleted()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var (export, _, _) = await Exports.ExportAsync(app.Factory, vic.Client, () => vic.RequestExportAsync(app.Guide.Id, "Native"));
        var key = await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.Where(e => e.Id == export.Id).Select(e => e.BlobKey!).SingleAsync(TestContext.Current.CancellationToken));
        key.Should().Be($"exports/{app.Guide.Id:N}/{export.Id:N}.zip");
        (await vic.GetAsync($"/media/{key}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "exports are never served as media");

        await GuideData.ExecuteAsync(app.Factory, db => db.ExportFiles.Where(e => e.Id == export.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.ExpiresUtc, DateTime.UtcNow.AddMinutes(-1)), TestContext.Current.CancellationToken));
        (await vic.GetAsync($"{Exports.Path(app.Guide.Id)}/{export.Id}/file")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var cleanup = scope.ServiceProvider.GetServices<IMaintenanceTask>().Single(t => t.GetType().Name == "ExportCleanupTask");
            await cleanup.RunAsync(TestContext.Current.CancellationToken);
            (await scope.ServiceProvider.GetRequiredService<IBlobStore>().ExistsAsync(key, TestContext.Current.CancellationToken)).Should().BeFalse();
        }

        (await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.AnyAsync(e => e.Id == export.Id, TestContext.Current.CancellationToken))).Should().BeFalse();
        (await vic.GetAsync($"{Exports.Path(app.Guide.Id)}/{export.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Progress_is_pushed_over_signalr_to_the_person_who_asked_and_nobody_else()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var eve = app.Browser(GuideFixture.Eve);
        await using var vicHub = await ConnectAsync(vic);
        await using var eveHub = await ConnectAsync(eve);
        var vicUpdates = new ConcurrentQueue<ExportDto>();
        var eveUpdates = new ConcurrentQueue<ExportDto>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vicHub.On<ExportDto>("exportUpdated", update =>
        {
            vicUpdates.Enqueue(update);
            if (update.Status is "Succeeded" or "Failed")
            {
                finished.TrySetResult();
            }
        });
        eveHub.On<ExportDto>("exportUpdated", eveUpdates.Enqueue);

        var accepted = await vic.RequestExportAsync(app.Guide.Id, "Native");
        var export = (await accepted.Content.ReadFromJsonAsync<ExportDto>(TestContext.Current.CancellationToken))!;
        await app.Factory.RunJobsAsync();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var updates = vicUpdates.ToList();
        updates.Should().OnlyContain(u => u.Id == export.Id && u.GuideId == app.Guide.Id && u.Format == "Native");
        updates.Select(u => u.Status).Should().StartWith("Running").And.EndWith("Succeeded");
        updates.Select(u => u.Progress).Should().BeInAscendingOrder().And.HaveCountGreaterThan(2);
        updates[^1].DownloadUrl.Should().Be($"{Exports.Path(app.Guide.Id)}/{export.Id}/file");
        updates[^1].Progress.Should().Be(100);
        eveUpdates.Should().BeEmpty("progress goes only to the person who asked for the export");
    }

    [Fact]
    public async Task Someone_who_lost_access_is_pushed_only_that_the_export_failed_WP_1()
    {
        // WP-1 (ADR 0084): each push checks the requester's access again. The export here is as the job leaves it
        // when it finishes just after Vic lost the guide: done, with the guide's title in its file name.
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Salaries of the board");
        await app.Factory.ShareAsync(guide.Id, GuideFixture.Vic, SharePermission.View);
        var vic = app.Browser(GuideFixture.Vic);
        await using var vicHub = await ConnectAsync(vic);
        var updates = new ConcurrentQueue<ExportDto>();
        using var received = new SemaphoreSlim(0);
        vicHub.On<ExportDto>("exportUpdated", update =>
        {
            updates.Enqueue(update);
            received.Release();
        });
        var now = DateTime.UtcNow;
        var export = new ExportFile
        {
            GuideId = guide.Id,
            RequestedByUserId = await app.Factory.UserIdAsync(GuideFixture.Vic),
            Format = ExportFormat.Markdown,
            Status = ExportStatus.Succeeded,
            Progress = 100,
            FileName = "Salaries of the board.zip",
            CreatedUtc = now,
            CompletedUtc = now,
            ExpiresUtc = now + ExportFile.Lifetime,
        };
        var notifier = app.Factory.Services.GetRequiredService<IExportNotifier>();

        await notifier.ExportChangedAsync(export, TestContext.Current.CancellationToken);
        (await received.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        updates.TryDequeue(out var named).Should().BeTrue();
        named!.FileName.Should().Be("Salaries of the board.zip", "Vic can still open the guide");
        named.DownloadUrl.Should().NotBeNull();

        await app.Factory.UnshareAsync(guide.Id, GuideFixture.Vic);
        await notifier.ExportChangedAsync(export, TestContext.Current.CancellationToken);
        (await received.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        updates.TryDequeue(out var withheld).Should().BeTrue();
        withheld!.Id.Should().Be(export.Id);
        withheld.GuideId.Should().Be(guide.Id, "the page that asked matches the message by it");
        withheld.Status.Should().Be("Failed");
        withheld.FailureReason.Should().Be("You can no longer open this guide.");
        withheld.FileName.Should().BeNull("the file name carries the guide's title");
        withheld.DownloadUrl.Should().BeNull();
        withheld.ExpiresUtc.Should().BeNull();
    }

    [Fact]
    public async Task The_progress_hub_refuses_people_who_are_not_signed_in()
    {
        using var anonymous = new TestBrowser(app.Factory);
        await using var hub = Hub(anonymous);

        var connect = () => hub.StartAsync(TestContext.Current.CancellationToken);

        await connect.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Every_viewer_of_a_guide_finds_the_export_menu()
    {
        var page = await app.Browser(GuideFixture.Vic).OpenAsync($"/guides/{app.Guide.Id}");

        page.QuerySelector("#export-menu")!.GetAttribute("data-guide-id").Should().Be(app.Guide.Id.ToString());
        page.QuerySelectorAll("[data-export-format]").Select(b => b.GetAttribute("data-export-format")).Should().Equal("Pdf", "Word", "Html", "Markdown", "Native");
        page.QuerySelectorAll("script[src]").Select(s => s.GetAttribute("src")!)
            .Should().Contain(s => s.StartsWith("/lib/signalr/dist/browser/signalr.min.", StringComparison.Ordinal))
            .And.Contain(s => s.StartsWith("/js/pages/export.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Exports_never_hold_a_password_typed_while_recording()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var recording = await Recorder.RecordGuideAsync(
            app.Factory,
            ed,
            Recorder.Click(1, "Password", "#pw", tag: "input", inputType: "password"),
            Recorder.Input(2, "Password", "#pw", PasswordSentinel, inputType: "password", text: PasswordSentinel),
            Recorder.Input(3, "PIN", "#pin", PasswordSentinel + "-pin", autocomplete: "current-password"),
            Recorder.Click(4, "Sign in", "#signin"));
        recording.Status.Should().Be("Complete");
        var guideId = recording.GuideId!.Value;

        foreach (var format in new[] { "Pdf", "Word", "Html", "Markdown", "Native" })
        {
            var (_, _, file) = await Exports.ExportAsync(app.Factory, ed, () => ed.RequestExportAsync(guideId, format));
            Exports.ReadableText(file).Should().Contain("Enter your password in").And.NotContain(PasswordSentinel, format);
        }

        app.Factory.Logs.AllText.Should().NotContain(PasswordSentinel);
    }

    private const string PasswordSentinel = "Pa55-Export-Sentinel-3b9c";

    private static void AssertBlurred(byte[] image) =>
        GuideData.SecretDetail(image).Should().BeLessThan(10, "the blurred region is destroyed in every export (PRV-02)");

    [GeneratedRegex("<img[^>]* src=\"([^\"]*)\"")]
    private static partial Regex ImageSource();

    private Task<(string Owner, DateTime Updated)> OwnerAndUpdatedAsync(Guid guideId) =>
        GuideData.QueryAsync(app.Factory, db => (from g in db.Guides
                                                 where g.Id == guideId
                                                 join u in db.Users on g.OwnerId equals u.Id
                                                 select new { u.DisplayName, g.UpdatedUtc })
            .Select(x => ValueTuple.Create(x.DisplayName, x.UpdatedUtc))
            .SingleAsync(TestContext.Current.CancellationToken));

    private HubConnection Hub(TestBrowser browser) => new HubConnectionBuilder()
        .WithUrl(new Uri(TestBrowser.BaseAddress, "hubs/exports"), options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => app.Factory.Server.CreateHandler();
            var cookies = browser.Cookies.GetCookieHeader(TestBrowser.BaseAddress);
            if (cookies.Length > 0)
            {
                options.Headers["Cookie"] = cookies;
            }
        })
        .AddJsonProtocol(options => options.PayloadSerializerOptions.PropertyNameCaseInsensitive = true)
        .Build();

    private async Task<HubConnection> ConnectAsync(TestBrowser browser)
    {
        var hub = Hub(browser);
        await hub.StartAsync(TestContext.Current.CancellationToken);
        return hub;
    }
}
