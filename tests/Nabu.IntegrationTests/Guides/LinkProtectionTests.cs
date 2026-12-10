using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// SHR-04, SHR-05 and SHR-11 (ADR 0060): a share link can ask for a password, which keeps everything of the guide
/// hidden (its title and images too) until it is given, and which counts wrong guesses per link and address; a link stops working
/// after its expiry; and a workspace's admins turn off every link, or every link anyone can open, in one go.
/// </summary>
public sealed class LinkProtectionTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private const string Password = "correct horse battery";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task A_link_with_a_password_shows_nothing_of_the_guide_until_the_password_is_given()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Claiming travel costs");
        var link = await SetLinkAsync(guide.Id, new { access = "Anyone", password = Password }, HttpStatusCode.Created);
        (link.GetProperty("hasPassword").GetBoolean(), link.GetProperty("isExpired").GetBoolean()).Should().Be((true, false));
        link.GetRawText().Should().NotContain(Password).And.NotContain("passwordHash");
        var token = TokenOf(link);
        var imageUrl = $"/s/{token}/steps/{guide.ImageStepId}/image";
        using var visitor = new TestBrowser(app.Factory);

        // Nothing of the guide, not even its title, and no image.
        var form = await visitor.OpenAsync($"/s/{token}");
        form.QuerySelector("#share-link-password-form").Should().NotBeNull();
        form.DocumentElement.OuterHtml.Should().NotContain("Claiming travel costs").And.NotContain("New expense");
        (await visitor.GetAsync(imageUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A wrong password says so; the right one opens the guide and its images, and the browser remembers it.
        var wrong = await visitor.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = "wrong password" });
        wrong.StatusCode.Should().Be(HttpStatusCode.OK);
        (await wrong.Content.ReadAsStringAsync(Ct)).Should().Contain("That password is not right.").And.NotContain("Claiming travel costs");
        await visitor.OpenAsync($"/s/{token}");
        var right = await visitor.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = Password });
        TestBrowser.Location(right).Should().Be($"/s/{token}");
        right.Headers.GetValues("Set-Cookie").Should().ContainSingle(c => c.StartsWith("__Host-nabu-link-", StringComparison.Ordinal))
            .Which.Should().Contain("secure").And.Contain("httponly").And.Contain("path=/");
        (await visitor.OpenAsync($"/s/{token}")).QuerySelector("h1")!.TextContent.Should().Be("Claiming travel costs");
        (await visitor.GetAsync(imageUrl)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // A new password locks the link again for everyone who gave the old one; removed, the link opens as before.
        link = await SetLinkAsync(guide.Id, new { password = "a brand new secret" }, HttpStatusCode.OK);
        link.GetProperty("hasPassword").GetBoolean().Should().BeTrue();
        (await visitor.OpenAsync($"/s/{token}")).QuerySelector("#share-link-password-form").Should().NotBeNull();
        (await visitor.GetAsync(imageUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        link = await SetLinkAsync(guide.Id, new { removePassword = true }, HttpStatusCode.OK);
        link.GetProperty("hasPassword").GetBoolean().Should().BeFalse();
        using var another = new TestBrowser(app.Factory);
        (await another.OpenAsync($"/s/{token}")).QuerySelector("h1")!.TextContent.Should().Be("Claiming travel costs");

        // Audited, never with the password.
        await app.Factory.RunJobsAsync();
        var changes = (await app.Factory.EventsAsync("link.protection_changed")).Where(e => e.Contains(guide.Id.ToString(), StringComparison.Ordinal)).ToList();
        changes.Should().HaveCount(3).And.OnlyContain(e => !e.Contains(Password, StringComparison.Ordinal) && !e.Contains("brand new", StringComparison.Ordinal));
        changes.Select(e => JsonDocument.Parse(e).RootElement.GetProperty("password").GetString()).Should().BeEquivalentTo(["set", "set", "removed"]);
        app.Factory.Logs.AllText.Should().NotContain(Password);
    }

    [Fact]
    public async Task A_workspace_link_with_a_password_asks_members_for_it_after_they_sign_in()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Ordering a laptop");
        var token = TokenOf(await SetLinkAsync(guide.Id, new { access = "Workspace", password = Password }, HttpStatusCode.Created));
        using var stranger = new TestBrowser(app.Factory);
        TestBrowser.Location(await stranger.GetAsync($"/s/{token}")).Should().StartWith("/Account/Login", "sign-in comes first");

        var nia = app.Browser(GuideFixture.Nia);
        var form = await nia.OpenAsync($"/s/{token}");
        form.QuerySelector("#share-link-password-form").Should().NotBeNull("members give the password too");
        await nia.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = Password });
        (await nia.OpenAsync($"/s/{token}")).QuerySelector("h1")!.TextContent.Should().Be("Ordering a laptop");
    }

    [Fact]
    public async Task Ten_wrong_passwords_shut_out_that_address_but_not_other_readers()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Resetting a password");
        var token = TokenOf(await SetLinkAsync(guide.Id, new { access = "Anyone", password = Password }, HttpStatusCode.Created));
        using var guesser = new TestBrowser(app.Factory);
        guesser.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, "203.0.113.66");
        for (var i = 0; i < 10; i++)
        {
            await guesser.OpenAsync($"/s/{token}");
            var wrong = await guesser.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = $"guess number {i}" });
            (await wrong.Content.ReadAsStringAsync(Ct)).Should().Contain("That password is not right.");
        }

        // Now even the right password is refused from that address, in any browser, until the wait is over.
        using var sameAddress = new TestBrowser(app.Factory);
        sameAddress.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, "203.0.113.66");
        await sameAddress.OpenAsync($"/s/{token}");
        var refused = await sameAddress.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = Password });
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("Too many wrong passwords were given for this link.").And.NotContain("Resetting a password");

        // A reader elsewhere is not locked out by someone else's guesses.
        using var reader = new TestBrowser(app.Factory);
        reader.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, "198.51.100.20");
        await reader.OpenAsync($"/s/{token}");
        var opened = await reader.SubmitAsync("#share-link-password-form", new Dictionary<string, string?> { ["Password"] = Password });
        TestBrowser.Location(opened).Should().Be($"/s/{token}");
        (await reader.OpenAsync($"/s/{token}")).QuerySelector("h1")!.TextContent.Should().Be("Resetting a password");
    }

    [Fact]
    public async Task A_link_stops_working_after_its_expiry()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Booking leave");
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var link = await SetLinkAsync(guide.Id, new { access = "Anyone", expiresOn = tomorrow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, HttpStatusCode.Created);
        link.GetProperty("expiresUtc").GetDateTime().Should().Be(tomorrow.AddDays(1).ToDateTime(TimeOnly.MinValue), "the link works to the end of that day in Ed's time zone (UTC here)");
        var token = TokenOf(link);
        using var visitor = new TestBrowser(app.Factory);
        (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var image = await visitor.GetAsync($"/s/{token}/steps/{guide.ImageStepId}/image");
        image.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var signed = TestBrowser.Location(image);
        (await visitor.GetAsync(signed)).StatusCode.Should().Be(HttpStatusCode.OK);

        // An expiry in the past, or with no end at the same time, is refused.
        (await (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { expiresUtc = DateTime.UtcNow.AddMinutes(-1) })).Content.ReadAsStringAsync(Ct))
            .Should().Contain("Choose an expiry in the future, at most ten years away.");
        (await (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { expiresUtc = DateTime.UtcNow.AddDays(3), removeExpiry = true })).Content.ReadAsStringAsync(Ct))
            .Should().Contain("Set an expiry or remove it, not both.");

        // Once the time has come, the link and its images are gone, as if revoked; its owner sees that it expired.
        await GuideData.ExecuteAsync(app.Factory, db => db.ShareLinks.Where(l => l.GuideId == guide.Id).ExecuteUpdateAsync(set => set.SetProperty(l => l.ExpiresUtc, DateTime.UtcNow.AddSeconds(-1)), Ct));
        (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await visitor.GetAsync($"/s/{token}/steps/{guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await visitor.GetAsync(signed)).StatusCode.Should().Be(HttpStatusCode.NotFound, "SHR-05 (ADR 0080): an image URL issued before stops too, as for a revoked link");
        var state = await (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/link")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        state.GetProperty("link").GetProperty("isExpired").GetBoolean().Should().BeTrue();

        // With no end, it works again.
        link = await SetLinkAsync(guide.Id, new { removeExpiry = true }, HttpStatusCode.OK);
        link.GetProperty("expiresUtc").ValueKind.Should().Be(JsonValueKind.Null);
        (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_password_must_be_long_enough_and_is_set_or_removed_not_both()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Filing a ticket");
        foreach (var body in new object[] { new { access = "Anyone", password = "short" }, new { access = "Anyone", password = new string('x', 129) } })
        {
            var response = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("A link's password has 8 to 128 characters.");
        }

        (await (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { password = Password, removePassword = true })).Content.ReadAsStringAsync(Ct))
            .Should().Contain("Set a new password or remove it, not both.");
        (await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.AnyAsync(l => l.GuideId == guide.Id, Ct))).Should().BeFalse("nothing was made");
    }

    [Fact]
    public async Task Admins_turn_off_every_link_or_every_link_anyone_can_open_in_one_go()
    {
        var open = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Public how-to");
        var internalGuide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Internal how-to");
        var openToken = TokenOf(await SetLinkAsync(open.Id, new { access = "Anyone" }, HttpStatusCode.Created));
        var internalToken = TokenOf(await SetLinkAsync(internalGuide.Id, new { access = "Workspace" }, HttpStatusCode.Created));
        var ada = app.Browser(GuideFixture.Ada);

        // Editors cannot; through the API, admins turn off the links anyone can open, and the members' links stay.
        (await Ed.SendJsonAsync(HttpMethod.Post, "/api/v1/workspace/share-links/revoke", new { anyoneOnly = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var first = await ada.SendJsonAsync(HttpMethod.Post, "/api/v1/workspace/share-links/revoke", new { anyoneOnly = true });
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        (await first.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("revoked").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        using var visitor = new TestBrowser(app.Factory);
        (await visitor.GetAsync($"/s/{openToken}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Browser(GuideFixture.Nia).GetAsync($"/s/{internalToken}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // From the settings page, every link.
        var settings = await ada.OpenAsync("/w/acme/settings");
        settings.QuerySelector("#share-link-count")!.TextContent.Should().Contain("share link");
        settings.QuerySelector("#revoke-links-form")!.GetAttribute("data-confirm").Should().Contain("Turn off these links now?");
        var done = await ada.SubmitAsync("#revoke-links-form", new Dictionary<string, string?> { ["AnyoneOnly"] = "false" });
        TestBrowser.Location(done).Should().Be("/w/acme/settings#share-links");
        (await ada.OpenAsync("/w/acme/settings")).QuerySelector(".alert")!.TextContent.Should().MatchRegex("share links? (was|were) turned off");
        (await app.Browser(GuideFixture.Nia).GetAsync($"/s/{internalToken}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.CountAsync(l => l.RevokedUtc == null, Ct))).Should().Be(0);

        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("link.revoked_all")).Select(e => JsonDocument.Parse(e).RootElement.GetProperty("scope").GetString()).Should().BeEquivalentTo(["anyone", "all"]);
    }

    private async Task<JsonElement> SetLinkAsync(Guid guideId, object body, HttpStatusCode expected)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guideId}/link", body);
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static string TokenOf(JsonElement link)
    {
        var url = link.GetProperty("url").GetString()!;
        return url[(url.LastIndexOf('/') + 1)..];
    }
}
