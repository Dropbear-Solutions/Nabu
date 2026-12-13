using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Endpoints;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// BRD-01, BRD-04 and IMG-07 (ADR 0066): the workspace's colour and logo across its pages and on its shared guides, a
/// colour sheet that depends on the colour alone, "Made with Nabu" under shared guides unless the workspace turns it
/// off (the source code link stays), and the colour among the annotation colours of the editor.
/// </summary>
public sealed class AppBrandingTests(OwnerFixture app) : IClassFixture<OwnerFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_colour_sheet_depends_on_the_colour_alone_and_is_cached_for_good()
    {
        using var anonymous = new TestBrowser(app.Factory);
        var sheet = await anonymous.GetAsync("/brand/8a2be2.css");
        sheet.StatusCode.Should().Be(HttpStatusCode.OK);
        sheet.Content.Headers.ContentType!.MediaType.Should().Be("text/css");
        sheet.Headers.CacheControl!.Public.Should().BeTrue();
        sheet.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromDays(365));
        sheet.Headers.CacheControl.Extensions.Should().Contain(e => e.Name == "immutable");
        var css = await sheet.Content.ReadAsStringAsync(Ct);
        css.Should().Contain("--nabu-brand: #8a2be2;").And.Contain("html.branded[data-bs-theme=dark]");

        foreach (var wrong in new[] { "/brand/8A2BE2.css", "/brand/zzzzzz.css", "/brand/8a2.css", "/brand/8a2be2.js", "/brand/8a2be2" })
        {
            (await anonymous.GetAsync(wrong)).StatusCode.Should().Be(HttpStatusCode.NotFound, wrong);
        }
    }

    [Fact]
    public async Task The_workspace_pages_wear_its_colour_and_logo_and_the_editor_offers_the_colour()
    {
        await SaveBrandingAsync(colour: string.Empty, credit: true);
        var plain = await app.Owner.OpenAsync("/w/acme");
        plain.DocumentElement.ClassList.Contains("branded").Should().BeFalse("without a colour, Nabu's own");
        plain.QuerySelector("link[href^='/brand/']").Should().BeNull();
        plain.QuerySelector(".navbar-brand")!.TextContent.Trim().Should().Be("Nabu");

        await SaveBrandingAsync(colour: "#8A2BE2", credit: true);
        await app.Owner.OpenAsync("/w/acme/settings");
        await app.Owner.SubmitAsync("form[action*='handler=Logo']", file: ("logo", "logo.png", TestImages.Png(400, 100), "image/png"));
        var page = await app.Owner.OpenAsync("/w/acme");
        page.DocumentElement.ClassList.Contains("branded").Should().BeTrue();
        page.QuerySelector("link[rel='stylesheet'][href='/brand/8a2be2.css']").Should().NotBeNull();
        var logo = page.QuerySelector(".navbar-brand img.navbar-logo")!;
        logo.GetAttribute("alt").Should().Be("Acme");
        logo.GetAttribute("src").Should().StartWith("/media/logos/");
        page.QuerySelector("footer")!.TextContent.Should().Contain("Nabu " + AppVersion.Current, "members see the version");

        // IMG-07: the colour is the editor's first annotation colour.
        var guide = await app.Factory.CreateGuideAsync("owner@example.com", "Branded guide");
        var editor = await app.Owner.OpenAsync($"/guides/{guide.Id}/edit");
        var style = JsonDocument.Parse(editor.QuerySelector("#editor-data")!.TextContent).RootElement.GetProperty("annotationStyle");
        style.GetProperty("brandColor").GetString().Should().Be("#8A2BE2");
        style.GetProperty("palette")[0].GetString().Should().Be("#8A2BE2");
        style.GetProperty("palette").GetArrayLength().Should().Be(Nabu.Core.Guides.AnnotationStyle.Palette.Count + 1);
    }

    [Fact]
    public async Task Shared_guides_wear_the_colours_and_say_made_with_nabu_unless_the_workspace_turns_it_off()
    {
        await SaveBrandingAsync(colour: "#e8590c", credit: true);
        var guide = await app.Factory.CreateGuideAsync("owner@example.com", "Shared and branded");
        var link = await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        link.IsSuccessStatusCode.Should().BeTrue(await link.Content.ReadAsStringAsync(Ct));
        var json = await link.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var shareUrl = new Uri(json.GetProperty("url").GetString()!).PathAndQuery;
        var embedUrl = new Uri(json.GetProperty("embedUrl").GetString()!).PathAndQuery;

        using var reader = new TestBrowser(app.Factory);
        var shared = await reader.OpenAsync(shareUrl);
        shared.DocumentElement.ClassList.Contains("branded").Should().BeTrue("readers outside the workspace see its colours");
        shared.QuerySelector("link[href='/brand/e8590c.css']").Should().NotBeNull();
        shared.QuerySelector("#nabu-credit")!.TextContent.Trim().Should().Be("Made with Nabu");
        shared.QuerySelector("footer a[href*='github.com']")!.TextContent.Should().Be("Source code (AGPL-3.0)");
        shared.DocumentElement.OuterHtml.Should().NotContain(AppVersion.Current, "a shared guide does not tell the server's version");
        var embedded = await reader.OpenAsync(embedUrl);
        embedded.QuerySelector("#nabu-credit")!.TextContent.Trim().Should().Be("Made with Nabu");
        embedded.QuerySelector(".embed-footer a")!.TextContent.Should().Be("Source code (AGPL-3.0)");
        embedded.DocumentElement.ClassList.Contains("branded").Should().BeTrue();

        var since = DateTime.UtcNow;
        await SaveBrandingAsync(colour: "#e8590c", credit: false);
        (await app.Owner.OpenAsync("/w/acme/settings")).QuerySelector("#show-nabu-credit")!.HasAttribute("checked").Should().BeFalse();
        shared = await reader.OpenAsync(shareUrl);
        shared.QuerySelector("#nabu-credit")!.TextContent.Trim().Should().BeEmpty();
        shared.QuerySelector("footer a[href*='github.com']").Should().NotBeNull("the source code is offered whatever the branding (ADR 0002)");
        var brandLink = shared.QuerySelector(".navbar-brand")!;
        (brandLink.QuerySelector("img")?.GetAttribute("alt") ?? brandLink.TextContent).Should().Contain("Acme", "the workspace's logo or name, not Nabu's");
        embedded = await reader.OpenAsync(embedUrl);
        embedded.QuerySelector("#nabu-credit").Should().BeNull();
        embedded.QuerySelector(".embed-footer a").Should().NotBeNull();

        var changes = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == "workspace.settings_changed" && m.OccurredUtc >= since)
            .Select(m => m.PayloadJson)
            .ToListAsync(Ct));
        changes.Select(c => JsonDocument.Parse(c).RootElement.GetProperty("changes").ToString()).Should().ContainSingle()
            .Which.Should().Be("{\"showNabuCredit\":\"false\"}");
        await SaveBrandingAsync(colour: string.Empty, credit: true);
    }

    [Fact]
    public async Task BRD_01_the_settings_page_warns_about_a_colour_text_cannot_be_read_in_and_still_saves_it()
    {
        // While the colour is chosen, the page asks the server, which uses the contrast code the app's colours use.
        await app.Owner.OpenAsync("/w/acme/settings");
        (await WarningAsync(app.Owner, "#ffcc00")).Should().Contain("1.5:1").And.Contain("4.5:1");
        (await WarningAsync(app.Owner, "fc0")).Should().Contain("1.5:1", "written short, it is the same colour");
        (await WarningAsync(app.Owner, "#0d6efd")).Should().BeNull("Nabu's blue reads on white at 4.5:1");
        (await WarningAsync(app.Owner, "not a colour")).Should().BeNull("the field's own check says what is wrong");
        (await WarningAsync(app.Owner, string.Empty)).Should().BeNull();

        // It warns and does not block: the colour is saved, and the page says so again when it opens.
        await SaveBrandingAsync("#ffcc00", credit: true);
        (await GuideData.QueryAsync(app.Factory, db => db.Workspaces.Where(w => w.Slug == "acme").Select(w => w.BrandColour).SingleAsync(Ct))).Should().Be("#ffcc00");
        var settings = await app.Owner.OpenAsync("/w/acme/settings");
        settings.QuerySelector("#brand-colour-contrast")!.GetAttribute("role").Should().Be("status");
        settings.QuerySelector("#brand-colour-contrast .alert")!.TextContent.Should().Contain("1.5:1");
        settings.QuerySelector("#brand-colour")!.GetAttribute("aria-describedby").Should().Contain("brand-colour-contrast");

        await SaveBrandingAsync("#198754", credit: true);
        (await app.Owner.OpenAsync("/w/acme/settings")).QuerySelector("#brand-colour-contrast .alert").Should().BeNull();
        await SaveBrandingAsync(colour: string.Empty, credit: true);
    }

    private static async Task<string?> WarningAsync(TestBrowser browser, string colour)
    {
        var response = await browser.GetAsync("/w/acme/settings?handler=Contrast&colour=" + Uri.EscapeDataString(colour));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.TryGetProperty("warning", out var warning) && warning.ValueKind == JsonValueKind.String ? warning.GetString() : null;
    }

    private async Task SaveBrandingAsync(string colour, bool credit)
    {
        await app.Owner.OpenAsync("/w/acme/settings");
        var saved = await app.Owner.SubmitAsync("#branding-form", new Dictionary<string, string?>
        {
            ["BrandColour"] = colour,
            ["ShowNabuCredit"] = credit ? "true" : "false",
        });
        TestBrowser.Location(saved).Should().Be("/w/acme/settings#branding");
    }
}
