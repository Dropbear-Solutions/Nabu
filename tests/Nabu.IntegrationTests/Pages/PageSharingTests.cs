using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Library;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// SHR-02 to SHR-07 and SHR-11 for pages (ADR 0074, as ADR 0060 for guides): a page's share link, through the guides'
/// code and dialog. It opens the page's own blocks and files, as a reader gets them, and nothing more: a guide on the
/// page shows only to a signed-in visitor who can read it in Nabu. Workspace links, passwords, expiry, embeds, the
/// workspace's policies and "turn off every link" work for pages as for guides; a revoked link, a page in the trash or
/// one deleted forever opens nothing.
/// </summary>
public sealed class PageSharingTests(PageFixture app) : IClassFixture<PageFixture>
{
    private const string Password = "correct horse battery";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task A_page_link_opens_the_page_and_its_files_and_guides_only_for_those_who_can_read_them_SHR_02()
    {
        var id = (await Ed.CreatePageAsync("Visitor guide", app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>Welcome, visitor.</p>" });
        var image = (await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image", new { text = "The lobby" }), GuideData.Screenshot(unique: true), "lobby.png", "image/png")).Id();
        var file = (await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "File"), "Map"u8.ToArray(), "map.txt", "text/plain")).Id();
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.Guide.Id });
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.PayrollGuide.Id });

        var created = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/link", new { access = "Anyone" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        created.Headers.Location!.OriginalString.Should().Be($"/api/v1/pages/{id}/link");
        var link = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var token = TokenOf(link);
        new Uri(link.GetProperty("embedUrl").GetString()!).AbsolutePath.Should().Be($"/embed/{token}");

        // Anyone: the page, its image and its file from the link's addresses; no guide, not even its title.
        using var visitor = new TestBrowser(app.Factory);
        var shared = await visitor.OpenAsync($"/s/{token}");
        shared.QuerySelector("#shared-page h1")!.TextContent.Should().Be("Visitor guide");
        shared.QuerySelector(".page-text")!.TextContent.Should().Be("Welcome, visitor.");
        var src = shared.QuerySelector($"figure[data-block-id='{image}'] img")!.GetAttribute("src")!;
        src.Should().StartWith($"/s/{token}/blocks/{image}/image?v=");
        var served = await visitor.FileAsync(src);
        (served.StatusCode, served.Content.Headers.ContentType!.MediaType).Should().Be((HttpStatusCode.OK, "image/webp"));
        (await visitor.FileAsync(shared.QuerySelector($"p[data-block-id='{file}'] a")!.GetAttribute("href")!)).StatusCode.Should().Be(HttpStatusCode.OK);
        shared.QuerySelectorAll(".page-guide-unavailable").Should().HaveCount(2);
        shared.DocumentElement.OuterHtml.Should().NotContain("How to file an expense").And.NotContain("Run the payroll");
        shared.QuerySelector("#open-in-nabu").Should().BeNull();

        // A link opens its own page's files only: not another page's, not a guide's steps, not the page's own address.
        (await visitor.GetAsync($"/s/{token}/blocks/{app.Page.ImageId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await visitor.GetAsync($"/s/{token}/steps/{app.Guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await visitor.GetAsync($"/pages/{id}/blocks/{image}/image")).StatusCode.Should().NotBe(HttpStatusCode.OK);

        // Signed in, a visitor gets the guides they can read in Nabu: Vic reads the handbook's guide, not the payroll one.
        var vic = await app.Browser(GuideFixture.Vic).OpenAsync($"/s/{token}");
        vic.QuerySelectorAll(".page-guide").Should().ContainSingle().Which.TextContent.Should().Contain("How to file an expense");
        vic.QuerySelectorAll(".page-guide-unavailable").Should().ContainSingle();
        vic.QuerySelector("#open-in-nabu")!.GetAttribute("href").Should().Be($"/pages/{id}");
        var mallory = await app.Browser(GuideFixture.Mallory).OpenAsync($"/s/{token}");
        (mallory.QuerySelectorAll(".page-guide-unavailable").Length, mallory.QuerySelector("#open-in-nabu")).Should().Be((2, null));

        // The page's share dialog now has the link, for people who manage the page.
        var viewer = await Ed.OpenAsync($"/pages/{id}");
        viewer.QuerySelector("#share-dialog #share-link-access").Should().NotBeNull();
        viewer.QuerySelector("#share-link-embed-code")!.ParentElement!.ParentElement!.QuerySelector("label")!.TextContent.Should().Be("Code to show the page in another site");
        (await app.Browser(GuideFixture.Vic).SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/link", new { access = "Anyone" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Browser(GuideFixture.Mallory).SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}/link", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Revoked, it opens nothing, files included; audited with the page.
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/link")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await visitor.GetAsync(src)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var changed = JsonDocument.Parse((await app.Factory.EventsAsync("link.changed")).Single(e => e.Contains(id.ToString(), StringComparison.Ordinal))).RootElement;
        (changed.GetProperty("pageId").GetGuid(), changed.TryGetProperty("guideId", out var guideId) && guideId.ValueKind != JsonValueKind.Null).Should().Be((id, false));
        (await app.Factory.EventsAsync("link.revoked")).Should().ContainSingle(e => e.Contains(id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Members_links_passwords_expiry_embeds_and_the_workspace_rules_hold_for_pages_SHR_03_to_SHR_07()
    {
        var id = (await Ed.CreatePageAsync("Members only", app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>For the team.</p>" });
        var token = TokenOf(await SetLinkAsync(id, new { access = "Workspace" }, HttpStatusCode.Created));

        // A members' link: sign in first; someone from another workspace gets nothing.
        using var visitor = new TestBrowser(app.Factory);
        TestBrowser.IsRedirect((await visitor.GetAsync($"/s/{token}")).StatusCode).Should().BeTrue();
        (await app.Browser(GuideFixture.Mallory).GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Browser(GuideFixture.Nia).OpenAsync($"/s/{token}")).QuerySelector("#shared-page h1")!.TextContent.Should().Be("Members only");
        (await visitor.OpenAsync($"/embed/{token}")).QuerySelector("#embed-unavailable")!.TextContent.Should().Contain("This page cannot be shown here.");

        // SHR-04: a password hides everything of the page until it is given.
        var link = await SetLinkAsync(id, new { access = "Anyone", password = Password }, HttpStatusCode.OK);
        (link.GetProperty("hasPassword").GetBoolean(), link.GetProperty("embedUrl").ValueKind).Should().Be((true, JsonValueKind.Null));
        var form = await visitor.OpenAsync($"/s/{token}");
        form.QuerySelector("h1")!.TextContent.Should().Contain("This page is protected");
        form.DocumentElement.OuterHtml.Should().NotContain("Members only").And.NotContain("For the team.");
        var wrong = await visitor.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = "wrong password" });
        (await wrong.Content.ReadAsStringAsync(Ct)).Should().Contain("That password is not right.");
        await visitor.OpenAsync($"/s/{token}");
        TestBrowser.Location(await visitor.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = Password })).Should().Be($"/s/{token}");
        (await visitor.OpenAsync($"/s/{token}")).QuerySelector("#shared-page h1")!.TextContent.Should().Be("Members only");
        (await app.Factory.EventsAsync("link.protection_changed")).Should().Contain(e => e.Contains(id.ToString(), StringComparison.Ordinal) && !e.Contains(Password, StringComparison.Ordinal));

        // SHR-06: without the password, other sites may show it.
        await SetLinkAsync(id, new { removePassword = true }, HttpStatusCode.OK);
        using var framed = new TestBrowser(app.Factory);
        var embed = await framed.OpenAsync($"/embed/{token}");
        embed.QuerySelector("#embedded-page h1")!.TextContent.Should().Be("Members only");
        embed.QuerySelector(".page-text")!.TextContent.Should().Be("For the team.");

        // ADM-03: while the workspace allows no links for anyone, the link is for members only.
        await SetPublicLinksAsync(false);
        TestBrowser.IsRedirect((await framed.GetAsync($"/s/{token}")).StatusCode).Should().BeTrue();
        (await framed.OpenAsync($"/embed/{token}")).QuerySelector("#embed-unavailable").Should().NotBeNull();
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/link", new { access = "Anyone" }).RefusedAsync())
            .Should().Contain("This workspace does not allow links for anyone. Choose workspace members.");
        await SetPublicLinksAsync(true);

        // SHR-05: an expired link is gone.
        await GuideData.ExecuteAsync(app.Factory, db => db.ShareLinks.Where(l => l.PageId == id).ExecuteUpdateAsync(set => set.SetProperty(l => l.ExpiresUtc, DateTime.UtcNow.AddSeconds(-1)), Ct));
        (await framed.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await SetLinkAsync(id, new { removeExpiry = true }, HttpStatusCode.OK);
        (await framed.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // SHR-11: turning off every link of the workspace turns off the pages' links too.
        var revoked = await app.Browser(GuideFixture.Ada).SendJsonAsync(HttpMethod.Post, "/api/v1/workspace/share-links/revoke", new { anyoneOnly = false });
        revoked.StatusCode.Should().Be(HttpStatusCode.OK);
        (await revoked.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("revoked").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        (await framed.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.CountAsync(l => l.PageId == id && l.RevokedUtc == null, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task A_page_link_and_its_embed_list_the_pages_contents_as_the_viewer_does_PAG_04()
    {
        var id = (await Ed.CreatePageAsync("Visiting the office", app.Handbook.Id)).Id();
        var arriving = (await Ed.AddBlockAsync(id, "Heading", new { text = "Arriving" })).Id();
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>Sign in at the desk.</p>" });
        var parking = (await Ed.AddBlockAsync(id, "Heading", new { text = "Parking", level = 3 })).Id();
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.Guide.Id });
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.PayrollGuide.Id });
        var token = TokenOf(await SetLinkAsync(id, new { access = "Anyone" }, HttpStatusCode.Created));

        // The link: a labelled list of the headings, each linking to its heading; a guide the visitor cannot read is not on it.
        using var visitor = new TestBrowser(app.Factory);
        var shared = await visitor.OpenAsync($"/s/{token}");
        Contents(shared).Should().Equal(($"h-{arriving:N}", "Arriving"), ($"h-{parking:N}", "Parking"));
        var nav = shared.QuerySelector("nav.page-contents")!;
        shared.GetElementById(nav.GetAttribute("aria-labelledby")!)!.TextContent.Should().Be("Contents");
        nav.ClassList.Should().NotContain("page-contents-compact");

        // Signed in, the guides the visitor can read are on it too, linking to their titles.
        var vic = await app.Browser(GuideFixture.Vic).OpenAsync($"/s/{token}");
        Contents(vic).Should().Equal(($"h-{arriving:N}", "Arriving"), ($"h-{parking:N}", "Parking"), ("g1-guide-title", "How to file an expense"));

        // The embed has the same list, folded under the page's title.
        using var framed = new TestBrowser(app.Factory);
        var embed = await framed.OpenAsync($"/embed/{token}");
        Contents(embed).Should().Equal(($"h-{arriving:N}", "Arriving"), ($"h-{parking:N}", "Parking"));
        embed.QuerySelector("#embedded-page nav.page-contents.page-contents-compact details summary")!.TextContent.Should().Be("Contents");

        // A page with a single heading has no list.
        var single = (await Ed.CreatePageAsync("One heading", app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(single, "Heading", new { text = "Only this" });
        var singleToken = TokenOf(await SetLinkAsync(single, new { access = "Anyone" }, HttpStatusCode.Created));
        (await visitor.OpenAsync($"/s/{singleToken}")).QuerySelector("nav.page-contents").Should().BeNull();
        (await framed.OpenAsync($"/embed/{singleToken}")).QuerySelector("nav.page-contents").Should().BeNull();
    }

    /// <summary>The page's contents list: each entry's target and text; every target is an element of the document.</summary>
    private static List<(string Anchor, string Text)> Contents(AngleSharp.Dom.IDocument document)
    {
        var links = document.QuerySelectorAll("nav.page-contents a").Select(a => (Anchor: a.GetAttribute("href")!.TrimStart('#'), Text: a.TextContent.Trim())).ToList();
        links.Should().AllSatisfy(link => document.GetElementById(link.Anchor).Should().NotBeNull(link.Anchor));
        return links;
    }

    [Fact]
    public async Task A_page_in_the_trash_opens_nothing_and_deleting_it_forever_deletes_its_links()
    {
        var id = (await Ed.CreatePageAsync("Short-lived page", app.Handbook.Id)).Id();
        var token = TokenOf(await SetLinkAsync(id, new { access = "Anyone" }, HttpStatusCode.Created));
        using var visitor = new TestBrowser(app.Factory);
        (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var entry = await GuideData.QueryAsync(app.Factory, db => db.TrashEntries.Where(e => e.ItemType == ItemType.Page && e.ItemId == id).Select(e => e.Id).SingleAsync(Ct));
        var ed = await app.Factory.UserIdAsync(GuideFixture.Ed);
        (await app.Factory.WithTrashAsync(t => t.DeleteForeverAsync(ed, entry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.AnyAsync(l => l.PageId == id, Ct))).Should().BeFalse();
    }

    private async Task<JsonElement> SetLinkAsync(Guid pageId, object body, HttpStatusCode expected)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{pageId}/link", body);
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private Task SetPublicLinksAsync(bool allowed) =>
        GuideData.ExecuteAsync(app.Factory, db => db.Workspaces.ExecuteUpdateAsync(set => set.SetProperty(w => w.AllowPublicLinks, allowed), Ct));

    private static string TokenOf(JsonElement link)
    {
        var url = link.GetProperty("url").GetString()!;
        return url[(url.LastIndexOf('/') + 1)..];
    }
}
