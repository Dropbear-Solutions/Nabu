using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Library;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// PAG-01 to PAG-05 (ADR 0059): pages put guides between rich text, headings, videos, images and files, with a table of
/// contents; the guides on them are read as each reader may read them now; templates start them; they live in folders
/// like guides, go to the trash like guides, and serve their files only from their own addresses.
/// </summary>
public sealed class PageTests(PageFixture app) : IClassFixture<PageFixture>
{
    private static readonly HtmlParser Parser = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    private TestBrowser Vic => app.Browser(GuideFixture.Vic);

    private TestBrowser Nia => app.Browser(GuideFixture.Nia);

    private TestBrowser Olive => app.Browser(GuideFixture.Olive);

    [Fact]
    public async Task A_page_puts_guides_between_text_and_its_table_of_contents_lists_its_headings_and_guides()
    {
        var page = await Ed.CreatePageAsync("Claiming expenses", app.Handbook.Id);
        var id = page.Id();
        page.GetProperty("permission").GetString().Should().Be("Manage");
        var intro = await Ed.AddBlockAsync(id, "Heading", new { text = "  Before   you <b>start</b> " });
        (intro.GetProperty("text").GetString(), intro.GetProperty("level").GetInt32()).Should().Be(("Before you <b>start</b>", 2));
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Read this <strong>first</strong>.</p><script>alert(1)</script><p><img src=x onerror=alert(2)></p>" });
        text.GetProperty("html").GetString().Should().Contain("<strong>first</strong>").And.NotContain("script").And.NotContain("onerror");
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.Guide.Id });
        var after = await Ed.AddBlockAsync(id, "Heading", new { text = "Afterwards", level = 3 });
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>Who this is for.</p>" }, atEnd: false);
        (await Ed.GetPageAsync(id)).Kinds().Should().Equal("Text", "Heading", "Text", "Guide", "Heading");

        // Readers of the folder read it: its headings and guides in the table of contents, in order, each leading to its place.
        var html = await Vic.HtmlAsync($"/pages/{id}");
        var document = Parser.ParseDocument(html);
        var entries = document.QuerySelectorAll(".page-contents a").Select(a => (Text: a.TextContent.Trim(), Target: a.GetAttribute("href")!)).ToList();
        entries.Select(e => e.Text).Should().Equal("Before you <b>start</b>", "How to file an expense", "Afterwards");
        foreach (var entry in entries)
        {
            entry.Target.Should().StartWith("#");
            document.GetElementById(entry.Target[1..]).Should().NotBeNull(entry.Text);
        }

        document.GetElementById($"h-{after.Id():N}")!.LocalName.Should().Be("h3");
        document.QuerySelector("h1")!.TextContent.Should().Be("Claiming expenses");
        html.Should().Contain("Click <strong>New expense</strong>", "the guide is on the page")
            .And.Contain("Wait for the receipt to upload.")
            .And.NotContain("alert(").And.NotContain("<b>start</b>");
        document.QuerySelector("#edit-page").Should().BeNull("Vic can only read the page");
        document.QuerySelector("#trash-page").Should().BeNull();

        // Its owner edits it, and moves it to the trash.
        var own = await Ed.OpenAsync($"/pages/{id}");
        own.QuerySelector("#edit-page")!.GetAttribute("href").Should().Be($"/pages/{id}/edit");
        own.QuerySelector("#trash-page").Should().NotBeNull();
    }

    [Fact]
    public async Task Callouts_and_dividers_show_as_in_guides_PAG_01()
    {
        var id = (await Ed.CreatePageAsync("Callouts", app.Handbook.Id)).Id();
        var tip = await Ed.AddBlockAsync(id, "Callout", new { html = "<p>Keep the <strong>receipt</strong>.</p><script>alert(1)</script>" });
        (tip.GetProperty("calloutStyle").GetString(), tip.GetProperty("html").GetString()).Should().Be(("Tip", "<p>Keep the <strong>receipt</strong>.</p>"), "a new callout is a tip, its text sanitised");
        var divider = await Ed.AddBlockAsync(id, "Divider");
        divider.GetProperty("calloutStyle").ValueKind.Should().Be(JsonValueKind.Null);
        var danger = await Ed.AddBlockAsync(id, "Callout", new { html = "<p>Never pay twice.</p>", calloutStyle = "Danger" });
        var warning = await Ed.UpdatedBlockAsync(id, danger, new { calloutStyle = "Warning" });
        (warning.GetProperty("calloutStyle").GetString(), warning.GetProperty("html").GetString()).Should().Be(("Warning", "<p>Never pay twice.</p>"), "the style changes alone");
        (await Ed.UpdateBlockAsync(id, warning, new { calloutStyle = 9 }).RefusedAsync()).Should().Contain("Choose tip, note, warning or danger.");
        (await Ed.GetPageAsync(id)).Kinds().Should().Equal("Callout", "Divider", "Callout");

        // Readers see them as the callouts of guides: labelled in words, not by colour alone, and a line.
        var document = Parser.ParseDocument(await Vic.HtmlAsync($"/pages/{id}"));
        var callouts = document.QuerySelectorAll(".page-callout[role=note]");
        callouts.Select(c => (c.GetAttribute("data-callout-style"), c.QuerySelector(".guide-callout-label")!.TextContent)).Should().Equal(("tip", "Tip"), ("warning", "Warning"));
        callouts[0].QuerySelector(".guide-callout-text")!.InnerHtml.Should().Be("<p>Keep the <strong>receipt</strong>.</p>");
        callouts[0].ClassList.Should().Contain("alert-success");
        document.QuerySelector($"hr.page-divider[data-block-id='{divider.Id()}']").Should().NotBeNull();

        // The editor offers both kinds.
        var editor = await Ed.OpenAsync($"/pages/{id}/edit");
        editor.QuerySelector("[data-add=Callout]").Should().NotBeNull();
        editor.QuerySelector("[data-add=Divider]").Should().NotBeNull();
        ((AngleSharp.Html.Dom.IHtmlTemplateElement)editor.GetElementById("body-Callout")!).Content.QuerySelectorAll(".block-callout-style option")
            .Select(o => o.GetAttribute("value")).Should().Equal("Tip", "Note", "Warning", "Danger");
    }

    [Fact]
    public async Task Each_reader_sees_the_guides_on_a_page_as_they_may_read_them_now()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        var travel = await app.Factory.CreateFolderAsync(acme, olive, "Travel");
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Book a trip", travel.Id, uniqueImage: true);
        // The page is in a folder without approvals, so what readers get of the guide is up to the guide's folder; a page's
        // own approvals are in PageVersionTests (ADR 0074).
        var id = (await Ed.CreatePageAsync("Travel", app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(id, "Guide", new { guideId = guide.Id });
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.PayrollGuide.Id });

        // Vic reads the trip guide; of the payroll guide, which he may not see, nothing shows but a note.
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("Book a trip").And.Contain("Click <strong>New expense</strong>")
            .And.Contain("The guide shown here is not available to you.").And.NotContain("Run the payroll");
        (await Ed.HtmlAsync($"/pages/{id}")).Should().Contain("Run the payroll").And.NotContain("not available to you");

        // The page shows the guide as it is now: a change reaches the page at once.
        await EditStepAsync(guide.Id, guide.ImageStepId, "<p>Click <strong>New trip</strong></p>");
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("Click <strong>New trip</strong>").And.NotContain("New expense");

        // C11 and COL-04: once the folder requires approvals, readers read the published version. PAG-03 (ADR 0080): so does
        // everyone on a page, the guide's editors included, who are told so and can open the draft.
        await GuideData.ExecuteAsync(app.Factory, db => db.Guides.Where(g => g.Id == guide.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.Status, Core.Guides.GuideStatus.Published), Ct));
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{travel.Id}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        await EditStepAsync(guide.Id, guide.ImageStepId, "<p>Click <strong>New journey</strong></p>");
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("New trip").And.NotContain("New journey").And.NotContain("page-guide-draft-note");
        var edsView = Parser.ParseDocument(await Ed.HtmlAsync($"/pages/{id}"));
        edsView.Body!.InnerHtml.Should().Contain("New trip").And.NotContain("New journey");
        var published = edsView.QuerySelectorAll(".page-guide").First(g => g.TextContent.Contains("Book a trip", StringComparison.Ordinal));
        published.QuerySelector(".page-guide-draft-note")!.TextContent.Should().Contain("This is the version of the guide approved last, which readers see.");
        published.QuerySelector(".page-guide-draft-note a")!.GetAttribute("href").Should().Be($"/guides/{guide.Id}");
        (await Ed.HtmlAsync($"/guides/{guide.Id}")).Should().Contain("New journey", "the guide's own viewer shows its editors the draft");

        // Its screenshots are the published version's, from the page's address for the block, for editors and readers alike.
        var screenshot = published.QuerySelector("img.step-image")!.GetAttribute("src")!;
        screenshot.Should().StartWith($"/pages/{id}/blocks/").And.Contain($"/rows/{guide.ImageStepId}/image");
        foreach (var reader in new[] { Vic, Ed })
        {
            var shot = await reader.FileAsync(screenshot);
            (shot.StatusCode, shot.Content.Headers.ContentType?.MediaType).Should().Be((HttpStatusCode.OK, "image/webp"));
        }

        // A guide never published is not shown to readers, nor to its editors, who are told why; nor is one in the trash, to anyone.
        var draft = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Claim mileage", travel.Id, uniqueImage: true);
        await Ed.AddBlockAsync(id, "Guide", new { guideId = draft.Id });
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("The guide shown here is waiting for approval.").And.NotContain("Claim mileage");
        var waiting = Parser.ParseDocument(await Ed.HtmlAsync($"/pages/{id}")).QuerySelectorAll(".page-guide-unavailable").Single();
        waiting.TextContent.Should().Contain("The guide shown here is waiting for approval.").And.Contain("Readers see this note until a version of the guide is approved.").And.NotContain("Claim mileage");
        waiting.QuerySelector("a")!.GetAttribute("href").Should().Be($"/guides/{draft.Id}");
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var reader in new[] { Vic, Ed })
        {
            (await reader.HtmlAsync($"/pages/{id}")).Should().Contain("The guide shown here is not available to you.").And.NotContain("Book a trip");
        }

        // Only a guide of this workspace the person can see goes on a page.
        var notes = (await Nia.CreatePageAsync("Nia's notes")).Id();
        var globex = await app.Factory.CreateGuideAsync(GuideFixture.Mallory, "Globex secrets");
        foreach (var guideId in new Guid?[] { app.PayrollGuide.Id, globex.Id, Guid.NewGuid(), null })
        {
            (await Nia.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{notes}/blocks", new { kind = "Guide", guideId }).RefusedAsync())
                .Should().Contain("Choose a guide of this workspace that you can see.");
        }
    }

    [Fact]
    public async Task Updating_a_source_guide_updates_the_page_and_a_pinned_version_does_not_change_PAG_03()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        var policies = await app.Factory.CreateFolderAsync(acme, olive, "Policies");
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Order a laptop", policies.Id, uniqueImage: true);
        await EditStepAsync(guide.Id, guide.ImageStepId, "<p>Open the <strong>shop</strong></p>");
        var launch = await SaveVersionAsync(guide.Id, "Launch");

        // The page is in a folder without approvals, so what readers get of the guide is up to the guide's folder; a page's
        // own approvals are in PageVersionTests (ADR 0074).
        var id = (await Ed.CreatePageAsync("Equipment", app.Handbook.Id)).Id();
        var live = await Ed.AddBlockAsync(id, "Guide", new { guideId = guide.Id });
        live.GetProperty("guideVersion").ValueKind.Should().Be(JsonValueKind.Null, "a guide block is live until it is pinned");
        var pinned = await Ed.AddBlockAsync(id, "Guide", new { guideId = guide.Id, guideVersion = launch });
        pinned.GetProperty("guideVersion").GetInt32().Should().Be(launch);
        (await JsonAsync(Ed, $"/api/v1/pages/{id}/guides/{guide.Id}/versions"))
            .EnumerateArray().Select(v => (v.GetProperty("number").GetInt32(), v.GetProperty("name").GetString())).Should().Contain((launch, "Launch"));

        // The source guide changes: the live block follows it, the pinned one stays as it was, images and all.
        await EditStepAsync(guide.Id, guide.ImageStepId, "<p>Open the <strong>catalogue</strong></p>");
        var document = Parser.ParseDocument(await Vic.HtmlAsync($"/pages/{id}"));
        var shown = document.QuerySelectorAll(".page-guide").ToList();
        shown[0].InnerHtml.Should().Contain("Open the <strong>catalogue</strong>").And.NotContain("shop");
        shown[1].InnerHtml.Should().Contain("Open the <strong>shop</strong>").And.NotContain("catalogue");
        shown[1].QuerySelector(".page-guide-pinned")!.TextContent.Should().Contain($"Version {launch} of this guide");
        var image = shown[1].QuerySelector("img.step-image")!.GetAttribute("src")!;
        image.Should().Be($"/pages/{id}/blocks/{pinned.Id()}/rows/{guide.ImageStepId}/image");
        var picture = await Vic.FileAsync(image);
        (picture.StatusCode, picture.Content.Headers.ContentType?.MediaType).Should().Be((HttpStatusCode.OK, "image/webp"));
        (await Vic.GetAsync($"/pages/{id}/blocks/{live.Id()}/rows/{guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound, "only a pinned block has version images");
        (await Vic.GetAsync($"/pages/{id}/blocks/{pinned.Id()}/rows/{Guid.NewGuid()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Unpinned, it follows the guide again.
        var unpinned = await Ed.UpdatedBlockAsync(id, pinned, new { guideVersion = 0 });
        unpinned.GetProperty("guideVersion").ValueKind.Should().Be(JsonValueKind.Null);
        (await Vic.HtmlAsync($"/pages/{id}")).Should().NotContain("shop").And.NotContain("page-guide-pinned");
        pinned = await Ed.UpdatedBlockAsync(id, unpinned, new { guideVersion = launch });

        // Only versions of the guide, and only versions the person may read: Nia can read the guide but not its history.
        (await Ed.UpdateBlockAsync(id, pinned, new { guideVersion = 999 }).RefusedAsync()).Should().Contain("Choose a version of the guide that you can see.");
        var nias = (await Nia.CreatePageAsync("Nia's equipment", policies.Id)).Id();
        (await JsonAsync(Nia, $"/api/v1/pages/{nias}/guides/{guide.Id}/versions")).GetArrayLength().Should().Be(0, "nothing of this guide was published to its readers");
        (await Nia.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{nias}/blocks", new { kind = "Guide", guideId = guide.Id, guideVersion = launch }).RefusedAsync())
            .Should().Contain("Choose a version of the guide that you can see.");

        // A reader who cannot see the guide sees a note, pinned or not.
        var payroll = await SaveVersionAsync(app.PayrollGuide.Id, "Year end");
        var secret = await Ed.AddBlockAsync(id, "Guide", new { guideId = app.PayrollGuide.Id, guideVersion = payroll });
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("The guide shown here is not available to you.").And.NotContain("Run the payroll");
        (await Vic.GetAsync($"/pages/{id}/blocks/{secret.Id()}/rows/{app.PayrollGuide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // COL-04: once the folder requires approvals, readers get a pinned version only if it was published to them.
        await GuideData.ExecuteAsync(app.Factory, db => db.Guides.Where(g => g.Id == guide.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.Status, Core.Guides.GuideStatus.Published), Ct));
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{policies.Id}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        var html = await Vic.HtmlAsync($"/pages/{id}");
        html.Should().Contain("The version of the guide shown here is not available to you.").And.NotContain("Open the <strong>shop</strong>");
        (await Vic.GetAsync(image)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.HtmlAsync($"/pages/{id}")).Should().Contain("Open the <strong>shop</strong>", "people who edit the guide read any of its versions");
        var published = (await JsonAsync(Nia, $"/api/v1/pages/{nias}/guides/{guide.Id}/versions")).EnumerateArray().Single();
        published.GetProperty("published").GetBoolean().Should().BeTrue();
        var number = published.GetProperty("number").GetInt32();
        await Ed.UpdatedBlockAsync(id, pinned, new { guideVersion = number });
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("Open the <strong>catalogue</strong>").And.Contain($"Version {number} of this guide");

        // ADR 0080: its screenshots come through a signed URL for Vic and the guide, which checks he may read that version.
        var screenshot = await Vic.FileAsync(image);
        (screenshot.StatusCode, screenshot.Content.Headers.ContentType?.MediaType).Should().Be((HttpStatusCode.OK, "image/webp"));
    }

    [Fact]
    public async Task Videos_come_from_YouTube_Vimeo_or_an_upload_and_nothing_loads_from_a_video_site_until_asked()
    {
        var id = (await Ed.CreatePageAsync("Videos", app.Handbook.Id)).Id();
        var youtube = await Ed.AddBlockAsync(id, "Video", new { videoUrl = "https://youtu.be/dQw4w9WgXcQ?t=42", text = "The form, start to end" });
        (youtube.GetProperty("videoProvider").GetString(), youtube.GetProperty("videoId").GetString(), youtube.GetProperty("videoUrl").GetString())
            .Should().Be(("YouTube", "dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
        var vimeo = await Ed.AddBlockAsync(id, "Video", new { videoUrl = "https://player.vimeo.com/video/76979871" });
        (vimeo.GetProperty("videoProvider").GetString(), vimeo.GetProperty("videoId").GetString()).Should().Be(("Vimeo", "76979871"));
        foreach (var address in new[] { "https://www.youtube.com.evil.example/watch?v=dQw4w9WgXcQ", "javascript:alert(1)", "https://vimeo.com/abc", "https://example.com/video.mp4" })
        {
            (await Ed.UpdateBlockAsync(id, vimeo, new { videoUrl = address }).RefusedAsync()).Should().Contain("Paste the address of a YouTube or Vimeo video, or upload an MP4 file.");
        }

        // Readers get a button for each: no frame until they press it, and only this page may frame the two players.
        var response = await Vic.GetAsync($"/pages/{id}");
        var html = await response.Content.ReadAsStringAsync(Ct);
        html.Should().Contain("data-player=\"https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ\"")
            .And.Contain("data-player=\"https://player.vimeo.com/video/76979871?dnt=1\"")
            .And.Contain("The form, start to end")
            .And.NotContain("<iframe");
        Csp(response).Should().Contain("frame-src 'self' https://www.youtube-nocookie.com https://player.vimeo.com;");
        var plain = (await Ed.CreatePageAsync("No videos", app.Handbook.Id)).Id();
        Csp(await Vic.GetAsync($"/pages/{plain}")).Should().Contain("frame-src 'self';").And.NotContain("youtube");

        // An uploaded MP4 plays from the page's own address, in pieces for seeking; nothing else passes for a video.
        var upload = await Ed.AddBlockAsync(id, "Video");
        (await Ed.UploadAsync(id, upload, GuideData.Screenshot(), "video.mp4", "video/mp4").RefusedAsync()).Should().Contain("Upload the video as an MP4 file.");
        var tooLarge = new byte[(1024 * 1024) + 1];
        PageApi.Mp4.CopyTo(tooLarge, 0);
        (await Ed.UploadAsync(id, upload, tooLarge, "long.mp4", "video/mp4").RefusedAsync()).Should().Contain("A video can be at most 1 MB.");
        upload = await Ed.UploadedAsync(id, upload, PageApi.Mp4, "intro.mp4", "video/mp4");
        upload.GetProperty("videoProvider").GetString().Should().Be("Upload");
        var video = await Vic.FileAsync(upload.GetProperty("fileUrl").GetString()!);
        video.StatusCode.Should().Be(HttpStatusCode.OK);
        video.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        Csp(video).Should().Be("default-src 'none'; sandbox");
        (await video.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(PageApi.Mp4);
        var part = await Vic.FileAsync(upload.GetProperty("fileUrl").GetString()!, range => range.Headers.Range = new RangeHeaderValue(4, 7));
        part.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await part.Content.ReadAsStringAsync(Ct)).Should().Be("ftyp");
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain($"src=\"{upload.GetProperty("fileUrl").GetString()!.Replace("&", "&amp;", StringComparison.Ordinal)}\"");
    }

    [Fact]
    public async Task GEN_07_page_images_get_renditions_and_srcset_as_steps_do_ADR_0074()
    {
        var id = (await Ed.CreatePageAsync("Wide form", app.Handbook.Id)).Id();
        var image = await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image", new { text = "The whole form" }), TestImages.UniquePng(1500, 900), "form.png", "image/png");
        var width = image.GetProperty("width").GetInt32();
        width.Should().Be(1500);
        var url = image.GetProperty("fileUrl").GetString()!;
        var blockId = image.GetProperty("id").GetGuid();

        // The viewer offers every size narrower than the image, and the image itself at its own width.
        var img = Parser.ParseDocument(await Vic.HtmlAsync($"/pages/{id}")).QuerySelector(".page-image img")!;
        img.GetAttribute("src").Should().Be(url);
        img.GetAttribute("srcset").Should().Be($"{url}&w=400 400w, {url}&w=800 800w, {url}&w=1280 1280w, {url} 1500w");
        img.GetAttribute("sizes").Should().Be("(min-width: 62rem) 60rem, 100vw");

        // A rendition is made when it is first asked for, and stored by what it shows, as a step's is.
        (await WidthOfAsync(Vic, $"{url}&w=800")).Should().Be(800);
        (await WidthOfAsync(Vic, $"{url}&w=401")).Should().Be(800, "the nearest size not smaller");
        (await WidthOfAsync(Vic, $"{url}&w=5000")).Should().Be(1500, "a size the image does not exceed is the image itself");
        var block = await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.AsNoTracking().SingleAsync(b => b.Id == blockId, Ct));
        block.ImageSourceHash.Should().Equal(ImageSource.Hash(block.FileKey!, null), "the database computes the hash the server renders by");
        var renditions = await GuideData.QueryAsync(app.Factory, db => db.ImageRenditions.AsNoTracking().Where(r => r.SourceHash == block.ImageSourceHash).ToListAsync(Ct));
        renditions.Select(r => (r.Size, r.Width)).Should().BeEquivalentTo([(800, 800)]);
        (await app.Browser(GuideFixture.Mallory).GetAsync($"{url}&w=800")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a rendition is no way round the page's permission");

        // The clean-up keeps it while the block shows the image.
        var now = DateTime.UtcNow;
        await app.Factory.SweepImagesAsync(now);
        (await GuideData.QueryAsync(app.Factory, db => db.ImageRenditions.AsNoTracking().SingleAsync(r => r.SourceHash == block.ImageSourceHash, Ct))).OrphanedUtc
            .Should().BeNull("a page shows it");

        // Through the page's share link, from the link's own addresses.
        var made = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/link", new { access = "Anyone" });
        made.IsSuccessStatusCode.Should().BeTrue(await made.Content.ReadAsStringAsync(Ct));
        var token = new Uri((await made.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString()!).AbsolutePath.Split('/')[^1];
        using (var visitor = new TestBrowser(app.Factory))
        {
            var shared = Parser.ParseDocument(await visitor.HtmlAsync($"/s/{token}")).QuerySelector(".page-image img")!;
            var candidates = shared.GetAttribute("srcset")!.Split(", ");
            candidates.Should().HaveCount(4).And.AllSatisfy(c => c.Should().StartWith($"/s/{token}/blocks/{blockId}/image?v="));
            (await WidthOfAsync(visitor, candidates[0].Split(' ')[0])).Should().Be(400);
        }

        // Once no block shows the image, its renditions go as a step's do.
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/blocks/{blockId}?rowVersion={Uri.EscapeDataString(image.GetProperty("rowVersion").GetString()!)}"))
            .IsSuccessStatusCode.Should().BeTrue();
        await app.Factory.SweepImagesAsync(now.AddMinutes(1));
        (await GuideData.QueryAsync(app.Factory, db => db.ImageRenditions.AsNoTracking().Where(r => r.SourceHash == block.ImageSourceHash).Select(r => r.OrphanedUtc).ToListAsync(Ct)))
            .Should().AllSatisfy(o => o.Should().NotBeNull());
    }

    /// <summary>The width of the WebP image an address answers with (through the signed URL it redirects to).</summary>
    private static async Task<int> WidthOfAsync(TestBrowser browser, string url)
    {
        var response = await browser.FileAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        using var bitmap = SkiaSharp.SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync(Ct));
        return bitmap.Width;
    }

    [Fact]
    public async Task Images_are_encoded_again_and_files_only_ever_download()
    {
        var id = (await Ed.CreatePageAsync("Forms", app.Handbook.Id)).Id();
        var image = await Ed.AddBlockAsync(id, "Image", new { text = "The expenses form" });
        (await Ed.UploadAsync(id, image, "<svg onload=alert(1)></svg>"u8.ToArray(), "form.svg", "image/svg+xml").RefusedAsync())
            .Should().Contain("The file is not an image Nabu can read (PNG, JPEG or WebP).");
        image = await Ed.UploadedAsync(id, image, GuideData.Screenshot(), "form.png", "image/png");
        (image.GetProperty("width").GetInt32(), image.GetProperty("height").GetInt32()).Should().Be((GuideData.ImageWidth, GuideData.ImageHeight));
        var picture = await Vic.FileAsync(image.GetProperty("fileUrl").GetString()!);
        picture.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        System.Text.Encoding.ASCII.GetString((await picture.Content.ReadAsByteArrayAsync(Ct))[8..12]).Should().Be("WEBP");
        Parser.ParseDocument(await Vic.HtmlAsync($"/pages/{id}")).QuerySelector(".page-image img")!.GetAttribute("alt").Should().Be("The expenses form");

        var file = await Ed.AddBlockAsync(id, "File", new { text = "Keep a copy" });
        (await Ed.UploadAsync(id, file, new byte[(1024 * 1024) + 1], "big.bin", "application/octet-stream").RefusedAsync()).Should().Contain("A file can be at most 1 MB.");
        file = await Ed.UploadedAsync(id, file, "<html><script>alert(1)</script></html>"u8.ToArray(), "../../notes<1>.html", "text/html");
        file.GetProperty("fileName").GetString().Should().Be("notes1.html");
        var download = await Vic.FileAsync(file.GetProperty("fileUrl").GetString()!);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        (download.Content.Headers.ContentDisposition.FileNameStar ?? download.Content.Headers.ContentDisposition.FileName).Should().Be("notes1.html");
        download.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        Csp(download).Should().Be("default-src 'none'; sandbox");
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("notes1.html").And.Contain("Keep a copy");

        // Headings and text take no file; a block's file is served only as its kind, and only from its own page.
        var heading = await Ed.AddBlockAsync(id, "Heading", new { text = "Forms" });
        (await Ed.UploadAsync(id, heading, GuideData.Screenshot(), "form.png", "image/png").RefusedAsync()).Should().Contain("Only image, file and video blocks take a file.");
        var other = (await Ed.CreatePageAsync("Other", app.Handbook.Id)).Id();
        (await Vic.GetAsync($"/pages/{other}/blocks/{image.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Vic.GetAsync($"/pages/{id}/blocks/{image.Id()}/file")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Vic.GetAsync($"/pages/{id}/blocks/{file.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Page_files_come_through_signed_urls_that_check_the_reader_on_every_request_PAG_02_SEC_15_ADR_0080()
    {
        // Olive's page in the payroll folder, which Vic reads only because she shows it to him.
        var id = (await Olive.CreatePageAsync("Payslips", app.Payroll.Id)).Id();
        var image = await Olive.UploadedAsync(id, await Olive.AddBlockAsync(id, "Image", new { text = "A payslip" }), TestImages.UniquePng(1500, 900), "payslip.png", "image/png");
        var file = await Olive.UploadedAsync(id, await Olive.AddBlockAsync(id, "File"), "Pay day is the 25th."u8.ToArray(), "dates.txt", "text/plain");
        var video = await Olive.UploadedAsync(id, await Olive.AddBlockAsync(id, "Video"), PageApi.Mp4, "intro.mp4", "video/mp4");
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{vic}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Each address of the page redirects to a short-lived URL issued to Vic that names the page.
        var signed = new List<string>();
        foreach (var block in new[] { image, file, video })
        {
            var url = await Vic.SignedUrlAsync(block.GetProperty("fileUrl").GetString()!);
            var query = System.Web.HttpUtility.ParseQueryString(new Uri(TestBrowser.BaseAddress, url).Query);
            (query["aud"], query["ctx"]).Should().Be(("u" + vic.ToString("N"), "p" + id.ToString("N")), url);
            (await Vic.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, url);
            signed.Add(url);
        }

        // GEN-07: the smaller copies of the image were made in the background when it was uploaded, so none waits for a reader.
        await app.Factory.RunJobsAsync();
        var hash = ImageSource.Hash(await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.Where(b => b.Id == image.Id()).Select(b => b.FileKey!).SingleAsync(Ct)), null);
        (await GuideData.QueryAsync(app.Factory, db => db.ImageRenditions.AsNoTracking().Where(r => r.SourceHash == hash).Select(r => r.Size).ToListAsync(Ct)))
            .Should().BeEquivalentTo([400, 800, 1280]);
        var small = await Vic.SignedUrlAsync(image.GetProperty("fileUrl").GetString()! + "&w=800");
        small.Should().StartWith("/media/renditions/");
        (await Vic.GetAsync(small)).StatusCode.Should().Be(HttpStatusCode.OK);
        signed.Add(small);

        // Nobody else can use Vic's URLs: not Ed, who can read the page himself, not a member of another workspace, not a
        // visitor, and not with the page swapped for another (the signature covers it).
        var other = (await Ed.CreatePageAsync("Other", app.Handbook.Id)).Id();
        using (var visitor = new TestBrowser(app.Factory))
        {
            foreach (var url in signed)
            {
                (await Ed.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
                (await app.Browser(GuideFixture.Mallory).GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
                (await visitor.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
                (await Vic.GetAsync(url.Replace(id.ToString("N"), other.ToString("N"), StringComparison.Ordinal))).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
            }
        }

        // A file replaced on the page is no longer served from the old file's URL.
        file = await Olive.UploadedAsync(id, file, "Pay day is the 28th."u8.ToArray(), "dates.txt", "text/plain");
        (await Vic.GetAsync(signed[1])).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await (await Vic.FileAsync(file.GetProperty("fileUrl").GetString()!)).Content.ReadAsStringAsync(Ct)).Should().Be("Pay day is the 28th.");

        // Once Vic loses access, the URLs he was given stop at once, long before they expire.
        (await Olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/access/users/{vic}", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var url in new[] { signed[0], signed[2], small })
        {
            (await Vic.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        }

        // A share link's addresses redirect to URLs issued to the link, never a person, which stop when it is turned off.
        var made = await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/link", new { access = "Anyone" });
        made.IsSuccessStatusCode.Should().BeTrue(await made.Content.ReadAsStringAsync(Ct));
        var token = new Uri((await made.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString()!).AbsolutePath.Split('/')[^1];
        using var anonymous = new TestBrowser(app.Factory);
        var shared = await anonymous.SignedUrlAsync($"/s/{token}/blocks/{video.Id()}/video");
        var audience = System.Web.HttpUtility.ParseQueryString(new Uri(TestBrowser.BaseAddress, shared).Query);
        (audience["aud"]![0], audience["ctx"]).Should().Be(('l', "p" + id.ToString("N")));
        var played = await anonymous.GetAsync(shared);
        (played.StatusCode, played.Content.Headers.ContentType!.MediaType).Should().Be((HttpStatusCode.OK, "video/mp4"));
        (await Olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/link")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await anonymous.GetAsync(shared)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Templates_start_a_page_with_headings_and_text_to_replace()
    {
        var templates = await Ed.SendJsonAsync(HttpMethod.Get, "/api/v1/pages/templates", antiforgery: false);
        templates.StatusCode.Should().Be(HttpStatusCode.OK);
        (await templates.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(t => t.GetProperty("key").GetString())
            .Should().Equal("blank", "sop", "onboarding", "training", "runbook", "ticket-response");

        var sop = await Ed.CreatePageAsync(null, app.Handbook.Id, "sop");
        sop.GetProperty("title").GetString().Should().Be("Standard operating procedure");
        sop.Kinds().Should().Equal(Enumerable.Repeat(new[] { "Heading", "Text" }, 5).SelectMany(k => k));
        sop.GetProperty("blocks").EnumerateArray().Where(b => b.GetProperty("kind").GetString() == "Heading").Select(b => b.GetProperty("text").GetString())
            .Should().Equal("Purpose", "Scope", "Roles and responsibilities", "Procedure", "Records and review");
        foreach (var (key, title) in new[] { ("onboarding", "Onboarding checklist"), ("training", "Training manual"), ("runbook", "Runbook"), ("ticket-response", "IT ticket response") })
        {
            var made = await Ed.CreatePageAsync(null, app.Handbook.Id, key);
            made.GetProperty("title").GetString().Should().Be(title);
            made.GetProperty("blocks").GetArrayLength().Should().BeGreaterThanOrEqualTo(6);
        }

        // Blank by default, in the person's own space when no folder is named.
        var blank = await Ed.CreatePageAsync(null);
        (blank.GetProperty("title").GetString(), blank.GetProperty("blocks").GetArrayLength()).Should().Be(("Untitled page", 0));
        var edId = await app.Factory.UserIdAsync(GuideFixture.Ed);
        var personal = await app.Factory.PersonalSpaceAsync(await app.Factory.WorkspaceIdAsync(GuideFixture.Acme), edId);
        blank.GetProperty("folderId").GetGuid().Should().Be(personal!.Id);

        (await Ed.SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { template = "evil" }).RefusedAsync()).Should().Contain("Choose one of the page templates.");
        (await Ed.SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { title = new string('x', 201) }).RefusedAsync()).Should().Contain("Enter a title of up to 200 characters.");
        (await Ed.SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { title = "Payroll notes", folderId = app.Payroll.Id }).RefusedAsync()).Should().Contain("You cannot add pages to this folder.");
        (await Vic.SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { title = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "Viewers make no pages");
    }

    [Fact]
    public async Task Readers_of_the_folder_read_a_page_and_only_people_who_can_edit_it_change_it()
    {
        var page = await Ed.CreatePageAsync("Read me", app.Handbook.Id);
        var id = page.Id();
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Hello</p>" });

        foreach (var reader in new[] { Vic, Nia })
        {
            (await reader.GetPageAsync(id)).GetProperty("permission").GetString().Should().Be("View");
            (await reader.UpdateBlockAsync(id, text, new { html = "<p>pwned</p>" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await reader.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = page.GetProperty("rowVersion").GetString(), title = "pwned" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await reader.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/blocks", new { kind = "Text", html = "<p>pwned</p>" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await reader.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await reader.GetAsync($"/pages/{id}/edit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await Ed.GetPageAsync(id)).GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Hello</p>");

        // A person's own space is theirs: a page there is for them and the admins only.
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{app.Page.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Browser(GuideFixture.Ada).GetPageAsync(app.Page.Id)).GetProperty("permission").GetString().Should().Be("Manage");

        // The editor carries the page and the titles of the guides on it that its editor can see.
        var gone = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Soon in the trash", app.Handbook.Id);
        var mine = (await Ed.CreatePageAsync("Guides", app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(mine, "Guide", new { guideId = app.Guide.Id });
        await Ed.AddBlockAsync(mine, "Guide", new { guideId = gone.Id });
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{gone.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var editor = await Ed.OpenAsync($"/pages/{mine}/edit");
        var data = JsonDocument.Parse(editor.GetElementById("editor-data")!.TextContent).RootElement;
        data.GetProperty("blocks").GetArrayLength().Should().Be(2);
        data.GetProperty("guides").EnumerateObject().Select(p => (p.Name, p.Value.GetString())).Should().Equal((app.Guide.Id.ToString(), "How to file an expense"));
        editor.QuerySelectorAll("#add-blocks [data-add]").Select(b => b.GetAttribute("data-add")).Should().Equal("Heading", "Text", "Callout", "Divider", "Guide", "Video", "Image", "File");
    }

    [Fact]
    public async Task A_stale_change_is_refused_and_a_page_holds_at_most_200_blocks()
    {
        var page = await Ed.CreatePageAsync("Busy page", app.Handbook.Id);
        var id = page.Id();
        var heading = await Ed.AddBlockAsync(id, "Heading", new { text = "One" });
        var renamed = await Ed.UpdatedBlockAsync(id, heading, new { text = "Two" });
        (await Ed.UpdateBlockAsync(id, heading, new { text = "Three" }).RefusedAsync(HttpStatusCode.Conflict)).Should().Contain("Someone else changed this block in the meantime.");
        (await Ed.UpdateBlockAsync(id, renamed, new { level = 4 }).RefusedAsync()).Should().Contain("A heading is of level 2 or 3.");
        (await Ed.UpdateBlockAsync(id, renamed, new { text = "   " }).RefusedAsync()).Should().Contain("Enter a heading of up to 200 characters.");

        // Every change to a block gives the page a new row version, which the answer carries for the next rename.
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = page.GetProperty("rowVersion").GetString(), title = "Renamed" }).RefusedAsync(HttpStatusCode.Conflict))
            .Should().Contain("Someone else changed this page in the meantime.");
        var added = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/blocks", new { kind = "Text", html = "<p>Two</p>", afterBlockId = heading.Id() });
        var answer = await added.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var saved = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = answer.GetProperty("pageRowVersion").GetString(), title = "  Renamed   page " });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        (await Ed.GetPageAsync(id)).GetProperty("title").GetString().Should().Be("Renamed page");

        // A new order names every block once.
        var second = answer.GetProperty("block").Id();
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/blocks/order", new { blockIds = new[] { second } }).RefusedAsync(HttpStatusCode.Conflict))
            .Should().Contain("The page's blocks changed in the meantime.");
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/blocks/order", new { blockIds = new[] { second, second } }).RefusedAsync(HttpStatusCode.Conflict))
            .Should().Contain("The page's blocks changed in the meantime.");
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/blocks/order", new { blockIds = new[] { second, heading.Id() } })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Ed.GetPageAsync(id)).Kinds().Should().Equal("Text", "Heading");

        // At most 200 blocks.
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            for (var i = 2; i < Page.MaxBlocks; i++)
            {
                db.PageBlocks.Add(new PageBlock { PageId = id, SortOrder = i, Kind = PageBlockKind.Text, Html = "<p>More</p>", Text = "More", CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow });
            }

            return Task.CompletedTask;
        });
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/blocks", new { kind = "Heading", text = "One too many" }).RefusedAsync())
            .Should().Contain("A page has at most 200 blocks.");
    }

    [Fact]
    public async Task A_page_in_the_trash_is_gone_until_restored_and_deleting_it_forever_removes_its_blocks_and_files()
    {
        var id = (await Ed.CreatePageAsync("Old policy", app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(id, "Heading", new { text = "Old" });
        var image = await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image"), GuideData.Screenshot(unique: true), "old.png", "image/png");
        var imageUrl = image.GetProperty("fileUrl").GetString()!;
        var key = await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.Where(b => b.Id == image.Id()).Select(b => b.FileKey!).SingleAsync(Ct));

        // "Move to trash" on the page asks first, then goes back to the library.
        var viewer = await Ed.OpenAsync($"/pages/{id}");
        viewer.QuerySelector("form[action*='handler=Trash']")!.GetAttribute("data-confirm").Should().Contain("Old policy");
        TestBrowser.Location(await Ed.SubmitAsync("form[action*='handler=Trash']")).Should().StartWith("/w/acme");
        foreach (var url in new[] { $"/pages/{id}", $"/pages/{id}/edit", $"/api/v1/pages/{id}", imageUrl })
        {
            (await Ed.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        }

        (await PageIdsAsync(Vic, app.Handbook.Id)).Should().NotContain(id);

        // The trash lists it as a page; restoring it brings it back whole.
        var trash = await Ed.OpenAsync("/trash");
        trash.QuerySelectorAll("tr[data-trash-entry] th").Select(th => th.TextContent.Trim()).Should().Contain("Page: Old policy");
        await Ed.SubmitAsync(Ed.FormNear("form[action*='handler=Restore']", "Old policy"));
        (await Ed.GetPageAsync(id)).Kinds().Should().Equal("Heading", "Image");
        (await Vic.FileAsync(imageUrl)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PageIdsAsync(Vic, app.Handbook.Id)).Should().Contain(id);

        // Deleted forever, its blocks go with it, and the storage clean-up then removes its files.
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await Ed.OpenAsync("/trash");
        await Ed.SubmitAsync(Ed.FormNear("form[action*='handler=DeleteForever']", "Old policy"));
        (await GuideData.QueryAsync(app.Factory, db => db.Pages.AnyAsync(p => p.Id == id, Ct))).Should().BeFalse();
        (await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.AnyAsync(b => b.PageId == id, Ct))).Should().BeFalse();
        var blobs = app.Factory.Services.GetRequiredService<IBlobStore>();
        (await blobs.ExistsAsync(key, Ct)).Should().BeTrue("the clean-up waits before it deletes");
        await app.Factory.SweepImagesAsync(DateTime.UtcNow);
        await app.Factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));
        (await blobs.ExistsAsync(key, Ct)).Should().BeFalse();
        (await blobs.ExistsAsync(await FileKeyAsync(app.Page.ImageId), Ct)).Should().BeTrue("the files of other pages stay");

        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("page.deleted")).Count(e => e.Contains(id.ToString(), StringComparison.Ordinal)).Should().Be(2);
        (await app.Factory.EventsAsync("page.restored")).Count(e => e.Contains(id.ToString(), StringComparison.Ordinal)).Should().Be(1);
        (await app.Factory.EventsAsync("page.purged")).Should().ContainSingle(e => e.Contains(id.ToString(), StringComparison.Ordinal)).Which.Should().Contain("\"reason\":\"manual\"");
    }

    [Fact]
    public async Task Deleting_a_folder_takes_its_pages_and_restoring_it_brings_them_back()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        var archive = await app.Factory.CreateFolderAsync(acme, olive, "Archive");
        var id = (await Ed.CreatePageAsync("Archived notes", archive.Id)).Id();

        var entry = await app.Factory.TrashFolderAsync(archive.Id, olive);
        (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.WithTrashAsync(t => t.RestoreAsync(olive, entry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await Ed.GetPageAsync(id)).GetProperty("title").GetString().Should().Be("Archived notes");
    }

    [Fact]
    public async Task The_library_lists_the_pages_of_a_folder_and_makes_new_ones_from_a_template()
    {
        var id = (await Ed.CreatePageAsync("Expense policy overview", app.Handbook.Id)).Id();
        var library = await Vic.OpenAsync($"/w/acme?folder={app.Handbook.Id}");
        library.QuerySelectorAll("#page-list a").Select(a => (a.TextContent.Trim(), a.GetAttribute("href"))).Should().Contain(("Expense policy overview", $"/pages/{id}"));
        library.QuerySelector("#new-page").Should().BeNull("Viewers make no pages");

        // Search finds pages by the words of their titles; filters that pages do not have leave them out. LIB-02 (ADR 0080):
        // Full-Text Search indexes a new page in the background, so the first search waits for it.
        (await PageTitlesUntilFoundAsync(Vic, "/w/acme?q=policy+overview", "Expense policy overview")).Should().Equal("Expense policy overview");
        (await Vic.OpenAsync("/w/acme?q=zzzz")).QuerySelector("#page-list").Should().BeNull();
        (await Vic.OpenAsync("/w/acme?domain=example.com")).QuerySelector("#page-list").Should().BeNull();

        // EDT-12 (ADR 0074): pages have a status, and the status filter applies to them as to guides; a new page is a draft.
        (await Vic.OpenAsync("/w/acme?status=draft&q=policy+overview")).QuerySelectorAll("#page-list a").Select(a => a.TextContent.Trim()).Should().Equal("Expense policy overview");
        (await Vic.OpenAsync("/w/acme?status=published&q=policy+overview")).QuerySelector("#page-list").Should().BeNull();
        (await PageIdsAsync(Vic, app.Handbook.Id)).Should().Contain(id);
        (await PageIdsAsync(app.Browser(GuideFixture.Mallory), null)).Should().NotContain(id);

        // "New page" makes one from a template, in the open folder, and opens the editor.
        var open = await Ed.OpenAsync($"/w/acme?folder={app.Handbook.Id}");
        open.QuerySelectorAll("#page-templates input[name=template]").Select(i => i.GetAttribute("value"))
            .Should().Equal("blank", "sop", "onboarding", "training", "runbook", "ticket-response");
        var created = await Ed.SubmitAsync("#new-page-dialog form", new Dictionary<string, string?> { ["title"] = "Onboarding for Sam", ["template"] = "onboarding" });
        var location = TestBrowser.Location(created);
        location.Should().MatchRegex("^/pages/[0-9a-f-]{36}/edit$");
        var made = await Ed.GetPageAsync(Guid.Parse(location.Split('/')[2]));
        (made.GetProperty("title").GetString(), made.GetProperty("folderId").GetGuid()).Should().Be(("Onboarding for Sam", app.Handbook.Id));
        made.Kinds().Should().HaveCount(8);
        (await Ed.HtmlAsync(location)).Should().Contain("editor-data");
    }

    private static string Csp(HttpResponseMessage response) => string.Join(' ', response.Headers.GetValues("Content-Security-Policy"));

    /// <summary>The titles in the library's list of pages at <paramref name="url"/>, once <paramref name="title"/> is among them or 45 seconds passed.</summary>
    private static async Task<List<string>> PageTitlesUntilFoundAsync(TestBrowser browser, string url, string title)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (true)
        {
            var titles = (await browser.OpenAsync(url)).QuerySelectorAll("#page-list a").Select(a => a.TextContent.Trim()).ToList();
            if (titles.Contains(title) || DateTime.UtcNow > deadline)
            {
                return titles;
            }

            await Task.Delay(250, Ct);
        }
    }

    private static async Task<List<Guid>> PageIdsAsync(TestBrowser browser, Guid? folderId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, folderId is { } id ? $"/api/v1/pages?folder={id}" : "/api/v1/pages", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(p => p.GetProperty("id").GetGuid())];
    }

    private Task<string> FileKeyAsync(Guid blockId) =>
        GuideData.QueryAsync(app.Factory, db => db.PageBlocks.Where(b => b.Id == blockId).Select(b => b.FileKey!).SingleAsync(Ct));

    /// <summary>EDT-12: Ed keeps the guide as it is now as a named version; answers its number.</summary>
    private async Task<int> SaveVersionAsync(Guid guideId, string name)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/versions", new { name });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("number").GetInt32();
    }

    /// <summary>The JSON of an API answer that must succeed.</summary>
    private static async Task<JsonElement> JsonAsync(TestBrowser browser, string url)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, url, antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task EditStepAsync(Guid guideId, Guid stepId, string html)
    {
        var guide = await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}", antiforgery: false);
        var rowVersion = (await guide.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == stepId).GetProperty("rowVersion").GetString();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}/steps/{stepId}", new { rowVersion, instructionHtml = html })).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
