using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// SHR-06, SHR-07 and SHR-10 (ADR 0060): only the sites a workspace's admins list may frame its guides, and only
/// through a link anyone can open without a password; every other page stays unframeable. The viewer, share links and
/// embeds show a guide as one list, one step at a time, or as text only (no screenshots at all), with a print button.
/// SHR-06 (ADR 0075): a link can list sites of its own, which may frame that guide only.
/// </summary>
public sealed class EmbedAndViewerModeTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    private TestBrowser Ada => app.Browser(GuideFixture.Ada);

    [Fact]
    public async Task Only_the_listed_sites_may_frame_a_guide_whose_link_anyone_can_open()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Requesting a refund");
        var link = await SetLinkAsync(guide.Id, new { access = "Anyone" });
        var embed = new Uri(link.GetProperty("embedUrl").GetString()!).PathAndQuery;
        embed.Should().MatchRegex("^/embed/[A-Za-z0-9_-]{43}$");
        using var visitor = new TestBrowser(app.Factory);

        // No site listed yet: the embed page answers, but only Nabu itself may frame it.
        var page = await visitor.GetAsync(embed);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        Csp(page).Should().Contain("frame-ancestors 'self';");
        page.Headers.Contains("X-Frame-Options").Should().BeFalse();
        var html = await page.Content.ReadAsStringAsync(Ct);
        html.Should().Contain("Requesting a refund").And.NotContain("navbar").And.NotContain("request-verification-token");
        (await StateAsync(guide.Id)).GetProperty("embedSites").GetInt32().Should().Be(0);

        // An admin lists two sites; bad addresses are refused and change nothing.
        var settings = await Ada.OpenAsync("/w/acme/settings");
        settings.QuerySelector("#embedding-form").Should().NotBeNull();
        await Ada.SubmitAsync("#embedding-form", new Dictionary<string, string?> { ["EmbedSitesText"] = "https://intranet.example.com/wiki" });
        (await Ada.OpenAsync("/w/acme/settings")).QuerySelector(".alert-danger")!.TextContent.Should().Contain("Write each site as its address");
        await Ada.SubmitAsync("#embedding-form", new Dictionary<string, string?> { ["EmbedSitesText"] = "https://Intranet.Example.com\nhttps://*.wiki.example.org" });
        (await Ada.OpenAsync("/w/acme/settings")).QuerySelector("#embed-sites")!.TextContent.Should().Be("https://intranet.example.com\nhttps://*.wiki.example.org");
        Csp(await visitor.GetAsync(embed)).Should().Contain("frame-ancestors 'self' https://intranet.example.com https://*.wiki.example.org;");
        (await StateAsync(guide.Id)).GetProperty("embedSites").GetInt32().Should().Be(2);

        // Every other page keeps refusing to be framed, by anyone.
        foreach (var url in new[] { $"/s/{embed[7..]}", $"/guides/{guide.Id}", "/w/acme" })
        {
            var other = await Ed.GetAsync(url);
            Csp(other).Should().Contain("frame-ancestors 'self';", url);
            other.Headers.GetValues("X-Frame-Options").Should().Equal(["SAMEORIGIN"], url);
        }

        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("workspace.settings_changed")).Should().Contain(e => e.Contains("https://*.wiki.example.org", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_link_lists_sites_of_its_own_that_may_frame_its_guide_and_no_other()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Claiming mileage");
        var other = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Claiming parking");
        var link = await SetLinkAsync(guide.Id, new { access = "Anyone", embedSites = new[] { "https://Partner.Example.net/", "https://*.help.example.net" } });
        link.GetProperty("embedSites").EnumerateArray().Select(s => s.GetString()).Should().Equal("https://partner.example.net", "https://*.help.example.net");
        var otherLink = await SetLinkAsync(other.Id, new { access = "Anyone" });
        otherLink.GetProperty("embedSites").GetArrayLength().Should().Be(0);
        using var visitor = new TestBrowser(app.Factory);

        var embed = new Uri(link.GetProperty("embedUrl").GetString()!).PathAndQuery;
        Csp(await visitor.GetAsync(embed)).Should().MatchRegex("frame-ancestors 'self'[^;]* https://partner\\.example\\.net https://\\*\\.help\\.example\\.net;");
        Csp(await visitor.GetAsync(new Uri(otherLink.GetProperty("embedUrl").GetString()!).PathAndQuery)).Should().NotContain("partner.example.net", "the sites are for that link only");
        Csp(await visitor.GetAsync($"/s/{embed[7..]}")).Should().Contain("frame-ancestors 'self';", "the link's own page is never framed");

        // Bad addresses are refused and change nothing; the guide's page shows the sites in its share dialog.
        foreach (var bad in new object[] { new[] { "http://partner.example.net" }, new[] { "https://partner.example.net/wiki" }, new[] { "" }, Enumerable.Range(1, 21).Select(i => $"https://site{i}.example.net").ToArray() })
        {
            var refused = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { embedSites = bad });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        (await StateAsync(guide.Id)).GetProperty("link").GetProperty("embedSites").GetArrayLength().Should().Be(2);
        (await Ed.OpenAsync($"/guides/{guide.Id}")).QuerySelector("#share-link-embed-sites-form").Should().NotBeNull();

        // An empty list removes them.
        (await SetLinkAsync(guide.Id, new { embedSites = Array.Empty<string>() })).GetProperty("embedSites").GetArrayLength().Should().Be(0);
        Csp(await visitor.GetAsync(embed)).Should().NotContain("partner.example.net");

        await app.Factory.RunJobsAsync();
        var changes = await app.Factory.EventsAsync("link.embed_sites_changed");
        changes.Should().Contain(e => e.Contains("https://partner.example.net https://*.help.example.net", StringComparison.Ordinal));
        changes.Should().Contain(e => e.Contains("\"sites\":\"none\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_link_for_members_or_with_a_password_never_shows_its_guide_inside_another_site()
    {
        var members = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Members only");
        var guarded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Behind a password");
        var membersLink = await SetLinkAsync(members.Id, new { access = "Workspace" });
        var guardedLink = await SetLinkAsync(guarded.Id, new { access = "Anyone", password = "correct horse battery" });
        membersLink.GetProperty("embedUrl").ValueKind.Should().Be(JsonValueKind.Null);
        guardedLink.GetProperty("embedUrl").ValueKind.Should().Be(JsonValueKind.Null);

        foreach (var (link, title) in new[] { (membersLink, "Members only"), (guardedLink, "Behind a password") })
        {
            var url = link.GetProperty("url").GetString()!;
            var token = url[(url.LastIndexOf('/') + 1)..];

            // Not even for a signed-in member: their cookies do not reach a page inside another site anyway.
            foreach (var browser in new[] { new TestBrowser(app.Factory), Ed })
            {
                var page = await browser.OpenAsync($"/embed/{token}");
                page.QuerySelector("#embed-unavailable")!.TextContent.Should().Contain("This guide cannot be shown here.");
                page.QuerySelector("#open-link")!.GetAttribute("href").Should().Be($"/s/{token}");
                page.DocumentElement.OuterHtml.Should().NotContain(title);
            }
        }

        // A revoked link's embed is gone.
        var revoked = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Soon revoked");
        var revokedEmbed = new Uri((await SetLinkAsync(revoked.Id, new { access = "Anyone" })).GetProperty("embedUrl").GetString()!).PathAndQuery;
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{revoked.Id}/link")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var visitor = new TestBrowser(app.Factory);
        (await visitor.GetAsync(revokedEmbed)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_guide_shows_as_one_list_one_step_at_a_time_or_as_text_only()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Changing a delivery address");
        var link = await SetLinkAsync(guide.Id, new { access = "Anyone" });
        var share = new Uri(link.GetProperty("url").GetString()!).PathAndQuery;
        var embed = new Uri(link.GetProperty("embedUrl").GetString()!).PathAndQuery;
        using var visitor = new TestBrowser(app.Factory);

        foreach (var (browser, url) in new[] { (Ed, $"/guides/{guide.Id}"), (visitor, share), (visitor, embed) })
        {
            // All steps, by default: the switcher, the print button and the screenshots.
            var all = await browser.OpenAsync(url);
            all.QuerySelector("article.guide")!.GetAttribute("data-guide-mode").Should().Be("scroll", url);
            all.QuerySelector(".guide-modes a[aria-current=true]")!.GetAttribute("data-guide-mode-link").Should().Be("scroll");
            all.QuerySelectorAll(".guide-modes a").Select(a => a.GetAttribute("href")).Should().Equal("?mode=scroll", "?mode=steps", "?mode=text");
            all.QuerySelector("[data-print-guide]").Should().NotBeNull(url);
            all.QuerySelectorAll("img.step-image").Should().ContainSingle(url);
            all.QuerySelector(".guide-slideshow").Should().BeNull();

            // Step by step: every step is still in the page (for readers without scripts), with the slideshow's buttons.
            var steps = await browser.OpenAsync(url + "?mode=steps");
            steps.QuerySelector("article.guide")!.GetAttribute("data-guide-mode").Should().Be("steps");
            steps.QuerySelector(".guide-slideshow")!.GetAttribute("data-position").Should().Be("{0} of {1}");
            steps.QuerySelectorAll(".guide-step").Should().HaveCount(2);

            // Text only: no screenshot is sent at all.
            var text = await browser.OpenAsync(url + "?mode=text");
            text.QuerySelector("article.guide")!.GetAttribute("data-guide-mode").Should().Be("text");
            text.QuerySelectorAll("img").Should().BeEmpty(url);
            text.QuerySelector(".guide-step .step-text")!.TextContent.Should().Be("Click New expense");
        }

        // A page that shows a guide among other things offers no modes.
        (await Ed.HtmlAsync($"/guides/{guide.Id}?mode=nonsense")).Should().Contain("data-guide-mode=\"scroll\"");
    }

    private async Task<JsonElement> SetLinkAsync(Guid guideId, object body)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guideId}/link", body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<JsonElement> StateAsync(Guid guideId) =>
        await (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}/link", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static string Csp(HttpResponseMessage response) => string.Join(' ', response.Headers.GetValues("Content-Security-Policy"));
}
