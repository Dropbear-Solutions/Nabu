using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// ADM-02 (name, logo, default link access), BRD-02 (the colour and footer text of exports), GEN-05 (auto zoom for new
/// guides) and ADM-10 (read-only email panel with a test email).
/// </summary>
public sealed class SettingsTests(OwnerFixture app) : IClassFixture<OwnerFixture>
{
    [Fact]
    public async Task Owners_change_the_name_and_default_link_access()
    {
        await app.Owner.OpenAsync("/w/acme/settings");
        var response = await app.Owner.SubmitAsync("form[action*='handler=Save']", new Dictionary<string, string?>
        {
            ["Input.Name"] = "  Acme   Corp ",
            ["Input.DefaultLinkAccess"] = "Anyone",
        });
        TestBrowser.Location(response).Should().Be("/w/acme/settings");

        var workspace = await WorkspaceAsync();
        (workspace.Name, workspace.DefaultLinkAccess).Should().Be(("Acme Corp", LinkAccess.Anyone));
        workspace.Slug.Should().Be("acme", "USR-11: a new name keeps the address, so links and bookmarks keep working");

        await app.Owner.OpenAsync("/w/acme/settings");
        await app.Owner.SubmitAsync("form[action*='handler=Save']", new Dictionary<string, string?> { ["Input.Name"] = "Acme", ["Input.DefaultLinkAccess"] = "Workspace" });
    }

    [Fact]
    public async Task Admins_choose_whether_new_guides_zoom_to_what_was_clicked_and_the_change_is_recorded()
    {
        // GEN-05 (ADR 0033): a new workspace zooms automatically (workspaces from before v0.5 do not, see the upgrade).
        await app.Factory.CreateOwnerOfNewWorkspaceAsync("zoom-owner@example.com", "Zoomers");
        (await GuideData.QueryAsync(app.Factory, db => db.Workspaces.Where(w => w.Name == "Zoomers").Select(w => w.AutoZoom).SingleAsync(TestContext.Current.CancellationToken)))
            .Should().BeTrue();

        // Other tests here save this form too, so each change states the value it sends.
        await Save(autoZoom: true);
        var since = DateTime.UtcNow;
        (await app.Owner.OpenAsync("/w/acme/settings")).QuerySelector("#Input_AutoZoom")!.HasAttribute("checked").Should().BeTrue();

        TestBrowser.Location(await Save(autoZoom: false)).Should().Be("/w/acme/settings");
        (await WorkspaceAsync()).AutoZoom.Should().BeFalse();
        var page = await app.Owner.OpenAsync("/w/acme/settings");
        page.QuerySelector("#Input_AutoZoom")!.HasAttribute("checked").Should().BeFalse();
        page.QuerySelector("label[for='Input_AutoZoom']")!.TextContent.Should().Be("Zoom screenshots to what was clicked");
        app.Owner.Messages().Should().Contain("Settings saved.");

        await Save(autoZoom: true);
        (await WorkspaceAsync()).AutoZoom.Should().BeTrue();

        // ADM-04: like every settings change, an audited event says what changed.
        var changes = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == "workspace.settings_changed" && m.OccurredUtc >= since)
            .OrderBy(m => m.OccurredUtc)
            .Select(m => m.PayloadJson)
            .ToListAsync(TestContext.Current.CancellationToken));
        changes.Select(c => JsonDocument.Parse(c).RootElement.GetProperty("changes").GetProperty("autoZoom").GetString()).Should().Equal("off", "on");

        async Task<HttpResponseMessage> Save(bool autoZoom)
        {
            await app.Owner.OpenAsync("/w/acme/settings");
            return await app.Owner.SubmitAsync("form[action*='handler=Save']", new Dictionary<string, string?> { ["Input.AutoZoom"] = autoZoom ? "true" : "false" });
        }
    }

    [Fact]
    public async Task Logos_are_re_encoded_and_served_only_through_signed_urls()
    {
        await app.Owner.OpenAsync("/w/acme/settings");
        var upload = await app.Owner.SubmitAsync("form[action*='handler=Logo']", file: ("logo", "logo.png", TestImages.Png(1200, 400), "image/png"));
        TestBrowser.Location(upload).Should().Be("/w/acme/settings#branding");

        var page = await app.Owner.OpenAsync("/w/acme/settings");
        var src = page.QuerySelector("img.workspace-logo")!.GetAttribute("src")!;
        src.Should().MatchRegex(@"^/media/logos/[0-9a-f]{32}/[0-9a-f]{32}\.webp\?exp=\d+&sig=[A-Za-z0-9_\-]{43}$");

        using var anonymous = new TestBrowser(app.Factory);
        var image = await anonymous.GetAsync(src);
        image.StatusCode.Should().Be(HttpStatusCode.OK, "a signed URL works without a session, like an <img> in a shared guide");
        image.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        image.Headers.CacheControl!.Private.Should().BeTrue();
        var bytes = await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        using (var decoded = SkiaSharp.SKBitmap.Decode(bytes))
        {
            (decoded.Width, decoded.Height).Should().Be((480, 160), "scaled to fit 512×160");
        }

        var unsigned = src[..src.IndexOf('?', StringComparison.Ordinal)];
        (await anonymous.GetAsync(unsigned)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync(src.Replace("sig=", "sig=A", StringComparison.Ordinal))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var otherKey = unsigned.Replace(".webp", "0.webp", StringComparison.Ordinal) + src[src.IndexOf('?', StringComparison.Ordinal)..];
        (await anonymous.GetAsync(otherKey)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the signature covers the key");

        // Replacing the logo deletes the old blob.
        var oldKey = (await WorkspaceAsync()).LogoBlobKey!;
        await app.Owner.SubmitAsync("form[action*='handler=Logo']", file: ("logo", "logo2.png", TestImages.Png(100, 100), "image/png"));
        var blobs = app.Factory.Services.GetRequiredService<IBlobStore>();
        (await blobs.ExistsAsync(oldKey, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await WorkspaceAsync()).LogoBlobKey.Should().NotBe(oldKey);
    }

    [Fact]
    public async Task Admins_set_the_colour_and_footer_text_of_exports_and_each_change_is_recorded()
    {
        var since = DateTime.UtcNow;
        await app.Owner.OpenAsync("/w/acme/settings");
        var saved = await app.Owner.SubmitAsync("#branding-form", new Dictionary<string, string?>
        {
            ["BrandColour"] = "8A2BE2",
            ["ExportFooter"] = "  Acme Ltd.\r\n  For internal use only.  ",
        });
        TestBrowser.Location(saved).Should().Be("/w/acme/settings#branding");
        var workspace = await WorkspaceAsync();
        (workspace.BrandColour, workspace.ExportFooter).Should().Be(("#8a2be2", "Acme Ltd. For internal use only."));

        var page = await app.Owner.OpenAsync("/w/acme/settings");
        app.Owner.Messages().Should().Contain("Settings saved.");
        page.QuerySelector("#brand-colour")!.GetAttribute("value").Should().Be("#8a2be2");
        page.QuerySelector("#brand-colour-picker")!.GetAttribute("value").Should().Be("#8a2be2");
        page.QuerySelector("#export-footer")!.GetAttribute("value").Should().Be("Acme Ltd. For internal use only.");
        page.QuerySelector("label[for='brand-colour']")!.TextContent.Should().Be("Colour");
        page.QuerySelector("#export-footer")!.GetAttribute("maxlength").Should().Be("200");

        // Neither a colour that is not one nor a footer that is too long is saved.
        await app.Owner.SubmitAsync("#branding-form", new Dictionary<string, string?> { ["BrandColour"] = "red;}body{display:none", ["ExportFooter"] = "Other" });
        await app.Owner.OpenAsync("/w/acme/settings");
        app.Owner.Messages().Should().Contain("Write the colour as # and six hexadecimal digits, such as #1a73e8.");
        await app.Owner.SubmitAsync("#branding-form", new Dictionary<string, string?> { ["BrandColour"] = "#8a2be2", ["ExportFooter"] = new string('x', 201) });
        await app.Owner.OpenAsync("/w/acme/settings");
        app.Owner.Messages().Should().Contain("Keep the footer text to 200 characters.");
        workspace = await WorkspaceAsync();
        (workspace.BrandColour, workspace.ExportFooter).Should().Be(("#8a2be2", "Acme Ltd. For internal use only."));

        // Emptied, exports go back to Nabu's blue and no footer text.
        await app.Owner.SubmitAsync("#branding-form", new Dictionary<string, string?> { ["BrandColour"] = string.Empty, ["ExportFooter"] = " " });
        workspace = await WorkspaceAsync();
        (workspace.BrandColour, workspace.ExportFooter).Should().Be(((string?)null, (string?)null));

        var changes = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == "workspace.settings_changed" && m.OccurredUtc >= since)
            .Select(m => m.PayloadJson)
            .ToListAsync(TestContext.Current.CancellationToken));
        changes.Select(c => JsonDocument.Parse(c).RootElement.GetProperty("changes").ToString()).Should().BeEquivalentTo(
            "{\"brandColour\":\"#8a2be2\",\"exportFooter\":\"changed\"}",
            "{\"brandColour\":\"default\",\"exportFooter\":\"removed\"}");
    }

    [Fact]
    public async Task Only_owners_and_admins_change_the_branding()
    {
        using var editor = await app.Owner.AddMemberAsync(app.Factory, "branding-editor@example.com", WorkspaceRole.Editor);
        TestBrowser.Location(await editor.GetAsync("/w/acme/settings")).Should().StartWith("/Account/AccessDenied");

        await editor.OpenAsync("/w/acme");
        var refused = await editor.PostAsync("/w/acme/settings?handler=Branding", new Dictionary<string, string?> { ["BrandColour"] = "#000000", ["ExportFooter"] = "Not mine" });
        TestBrowser.Location(refused).Should().StartWith("/Account/AccessDenied");
        (await WorkspaceAsync()).ExportFooter.Should().NotBe("Not mine");
    }

    [Fact]
    public async Task Uploads_that_are_not_images_are_refused()
    {
        await app.Owner.OpenAsync("/w/acme/settings");
        var before = (await WorkspaceAsync()).LogoBlobKey;

        await app.Owner.SubmitAsync("form[action*='handler=Logo']", file: ("logo", "logo.png", "<svg onload=alert(1)>"u8.ToArray(), "image/png"));
        await app.Owner.OpenAsync("/w/acme/settings");

        app.Owner.Messages().Should().Contain("Upload a PNG, JPEG or WebP image.");
        (await WorkspaceAsync()).LogoBlobKey.Should().Be(before);
    }

    [Fact]
    public async Task The_email_panel_shows_the_configuration_and_sends_a_test_email()
    {
        var page = await app.Owner.OpenAsync("/w/acme/settings");
        var panel = page.QuerySelector("#email-panel")!.TextContent;
        panel.Should().Contain("SMTP").And.Contain("nabu@nabu.test").And.Contain("localhost:2525");

        var queued = await app.Owner.PostAsync("/w/acme/settings?handler=TestEmail", new Dictionary<string, string?>());
        queued.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await queued.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var token = json.RootElement.GetProperty("token").GetString()!;
        json.RootElement.GetProperty("to").GetString().Should().Be("owner@example.com");

        (await StatusAsync(app.Owner, token)).Should().Be("queued");
        await app.Factory.RunJobsAsync();
        (await StatusAsync(app.Owner, token)).Should().Be("sent");
        app.Factory.Outbox.AllTo("owner@example.com").Should().Contain(m => m.Subject == "Nabu test email");

        // The status token belongs to the admin who sent it.
        using var otherAdmin = await app.Owner.AddMemberAsync(app.Factory, "other-admin@example.com", WorkspaceRole.Admin);
        (await otherAdmin.GetAsync($"/w/acme/settings?handler=TestEmailStatus&token={Uri.EscapeDataString(token)}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<string> StatusAsync(TestBrowser browser, string token)
    {
        var response = await browser.GetAsync($"/w/acme/settings?handler=TestEmailStatus&token={Uri.EscapeDataString(token)}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return json.RootElement.GetProperty("status").GetString()!;
    }

    private async Task<Workspace> WorkspaceAsync()
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Workspaces.AsNoTracking().SingleAsync(w => w.Name.StartsWith("Acme"), TestContext.Current.CancellationToken);
    }
}
