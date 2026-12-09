using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// ADM-03 (ADR 0044): an owner or admin can stop the workspace's guides reaching people outside it. With links for
/// anyone turned off, such links work for members only and no new one can be made; with guests turned off, nobody can
/// be invited as a guest and guests lose their access. Nothing is deleted: turning either back on restores it.
/// ADM-03 and SHR-05 (ADR 0075): a workspace can ask for a password on links anyone can open and limit the days a link
/// works; the rules hold for links made or opened to anyone from then on, and the settings page counts older links that
/// do not meet them.
/// </summary>
public sealed class SharingPolicyTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Ed = "ed@example.com";
    private const string Vic = "vic@example.com";
    private const string Gus = "gus@example.com";

    private NabuAppFactory _factory = null!;
    private TestBrowser _olive = null!;
    private TestBrowser _ed = null!;
    private TestBrowser _vic = null!;
    private TestBrowser _gus = null!;
    private SeededGuide _guide = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _olive = new TestBrowser(_factory);
        await _olive.SetupOwnerAsync(_factory);
        var acme = await _factory.WorkspaceIdAsync("Acme");
        var olive = await _factory.UserIdAsync("owner@example.com");
        await _factory.AddMemberAsync(acme, Ed, WorkspaceRole.Editor);
        await _factory.AddMemberAsync(acme, Vic, WorkspaceRole.Viewer);
        var gus = await _factory.AddMemberAsync(acme, Gus, WorkspaceRole.Guest);
        _guide = await _factory.CreateGuideAsync(Ed, "Onboarding a supplier");
        await _factory.GrantAsync(acme, ItemRef.Guide(_guide.Id), gus, AccessLevel.View, olive);
        _ed = await SignInAsync(Ed);
        _vic = await SignInAsync(Vic);
        _gus = await SignInAsync(Gus);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in new[] { _olive, _ed, _vic, _gus })
        {
            browser.Dispose();
        }

        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task With_links_for_anyone_off_they_work_for_members_only_until_turned_back_on()
    {
        var created = await _ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/link", new { access = "Anyone" });
        created.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);
        var url = new Uri((await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString()!).PathAndQuery;
        using var visitor = new TestBrowser(_factory);
        (await visitor.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, "anyone can open it");

        await SetPolicyAsync(allowPublicLinks: false, allowGuests: true);
        var refused = await visitor.GetAsync(url);
        TestBrowser.IsRedirect(refused.StatusCode).Should().BeTrue("a visitor who is not signed in is asked to sign in, as for a members' link");
        TestBrowser.Location(refused).Should().StartWith("/Account/Login");
        (await _vic.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, "members still open it");
        var link = await (await _ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}/link", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        link.GetProperty("link").GetProperty("access").GetString().Should().Be("Workspace", "the dialog shows who can open it now");
        var again = await _ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/link", new { access = "Anyone" });
        again.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await again.Content.ReadAsStringAsync(Ct)).Should().Contain("does not allow links for anyone");
        (await _ed.OpenAsync($"/guides/{_guide.Id}")).QuerySelector("#share-link-access option[value='Anyone']").Should().BeNull();

        await SetPolicyAsync(allowPublicLinks: true, allowGuests: true);
        (await visitor.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, "the link was kept as it was");

        await _factory.RunJobsAsync();
        (await _factory.EventsAsync("workspace.settings_changed")).Should().Contain(e => e.Contains("\"publicLinks\":\"not allowed\""));
    }

    [Fact]
    public async Task With_guests_off_they_lose_access_and_none_can_be_invited_until_turned_back_on()
    {
        (await _gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK);

        await SetPolicyAsync(allowPublicLinks: true, allowGuests: false);
        (await _gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a guest's membership counts for nothing now");
        var settings = await _olive.OpenAsync("/w/acme/settings");
        settings.QuerySelector("#guest-count")!.TextContent.Should().Contain("1 guest");
        settings.QuerySelector("#allow-guests")!.HasAttribute("checked").Should().BeFalse();
        await _olive.OpenAsync("/w/acme/members");
        var invited = await _olive.PostAsync("/w/acme/members?handler=Invite", new Dictionary<string, string?> { ["Invite.Email"] = "outsider@example.com", ["Invite.Role"] = nameof(WorkspaceRole.Guest) });
        (await _olive.OpenAsync(TestBrowser.IsRedirect(invited.StatusCode) ? TestBrowser.Location(invited) : "/w/acme/members")).Body!.TextContent.Should().Contain("This workspace does not allow guests.");

        await SetPolicyAsync(allowPublicLinks: true, allowGuests: true);
        (await _gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK, "their access is back as it was");
    }

    [Fact]
    public async Task With_a_password_required_links_anyone_can_open_need_one_and_older_ones_are_counted()
    {
        var older = await LinkAsync(_guide.Id, new { access = "Anyone" }, HttpStatusCode.Created);
        await SetPolicyAsync(allowPublicLinks: true, allowGuests: true, requirePassword: true);

        var settings = await _olive.OpenAsync("/w/acme/settings");
        settings.QuerySelector("#require-link-password")!.HasAttribute("checked").Should().BeTrue();
        settings.QuerySelector("#links-without-password")!.TextContent.Should().Be("1 link that anyone can open has no password.");
        var state = await (await _ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}/link", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        state.GetProperty("requirePublicLinkPassword").GetBoolean().Should().BeTrue();

        // A new link for anyone needs its password at once; one for members does not, until it is opened to anyone.
        var guide = await _factory.CreateGuideAsync(Ed, "Paying an invoice");
        (await RefusalAsync(guide.Id, new { access = "Anyone" })).Should().Be("This workspace asks for a password on links that anyone can open. Set a password for the link.");
        (await LinkAsync(guide.Id, new { access = "Anyone", password = "correct horse battery" }, HttpStatusCode.Created)).GetProperty("hasPassword").GetBoolean().Should().BeTrue();
        (await RefusalAsync(guide.Id, new { removePassword = true })).Should().Be("This workspace asks for a password on links that anyone can open, so this one keeps its password.");
        var members = await _factory.CreateGuideAsync(Ed, "Ordering a laptop");
        await LinkAsync(members.Id, new { access = "Workspace" }, HttpStatusCode.Created);
        (await RefusalAsync(members.Id, new { access = "Anyone" })).Should().StartWith("This workspace asks for a password");
        (await LinkAsync(members.Id, new { access = "Anyone", password = "correct horse battery" }, HttpStatusCode.OK)).GetProperty("access").GetString().Should().Be("Anyone");

        // The older link is left as it was: anyone still opens it, and changing its expiry is allowed.
        using var visitor = new TestBrowser(_factory);
        (await visitor.GetAsync(new Uri(older.GetProperty("url").GetString()!).PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.OK);
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        (await LinkAsync(_guide.Id, new { expiresOn = tomorrow }, HttpStatusCode.OK)).GetProperty("hasPassword").GetBoolean().Should().BeFalse();

        await _factory.RunJobsAsync();
        (await _factory.EventsAsync("workspace.settings_changed")).Should().Contain(e => e.Contains("\"publicLinkPassword\":\"required\""));
    }

    [Fact]
    public async Task With_a_limit_on_days_new_links_get_a_last_day_and_no_later_one_can_be_chosen()
    {
        await LinkAsync(_guide.Id, new { access = "Workspace" }, HttpStatusCode.Created);
        await SetPolicyAsync(allowPublicLinks: true, allowGuests: true, maxDays: "30");

        var settings = await _olive.OpenAsync("/w/acme/settings");
        settings.QuerySelector("#max-link-days")!.GetAttribute("value").Should().Be("30");
        settings.QuerySelector("#links-too-long")!.TextContent.Should().Be("1 link works for longer than allowed.");
        var state = await (await _ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}/link", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        state.GetProperty("maxExpiryDays").GetInt32().Should().Be(30);

        // A new link works to the end of the 30th day after today in Ed's time zone (UTC here), unless an earlier day is chosen.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var guide = await _factory.CreateGuideAsync(Ed, "Paying an invoice");
        var link = await LinkAsync(guide.Id, new { access = "Anyone" }, HttpStatusCode.Created);
        link.GetProperty("expiresUtc").GetDateTime().Should().Be(today.AddDays(31).ToDateTime(TimeOnly.MinValue));
        (await RefusalAsync(guide.Id, new { expiresOn = Day(today.AddDays(31)) })).Should().Be("Links in this workspace work for at most 30 days. Choose an earlier day.");
        (await RefusalAsync(guide.Id, new { expiresUtc = DateTime.UtcNow.AddDays(40) })).Should().StartWith("Links in this workspace work for at most 30 days.");
        (await RefusalAsync(guide.Id, new { removeExpiry = true })).Should().Be("Links in this workspace stop working within 30 days, so this one needs a last day.");
        (await LinkAsync(guide.Id, new { expiresOn = Day(today.AddDays(10)) }, HttpStatusCode.OK)).GetProperty("expiresUtc").GetDateTime().Should().Be(today.AddDays(11).ToDateTime(TimeOnly.MinValue));

        // The older link keeps working with no end, until it is opened to anyone, which gives it the last allowed day.
        (await LinkAsync(_guide.Id, new { password = "correct horse battery" }, HttpStatusCode.OK)).GetProperty("expiresUtc").ValueKind.Should().Be(JsonValueKind.Null);
        (await LinkAsync(_guide.Id, new { access = "Anyone" }, HttpStatusCode.OK)).GetProperty("expiresUtc").GetDateTime().Should().Be(today.AddDays(31).ToDateTime(TimeOnly.MinValue));
        (await _olive.OpenAsync("/w/acme/settings")).QuerySelector("#links-outside-policy").Should().BeNull("every link now meets the rules");
    }

    [Fact]
    public async Task A_limit_on_days_outside_1_to_3650_is_refused()
    {
        await SetPolicyAsync(allowPublicLinks: true, allowGuests: true, maxDays: "30");
        foreach (var days in new[] { "0", "3651", "a month" })
        {
            await SetPolicyAsync(allowPublicLinks: true, allowGuests: true, maxDays: days);
            var page = await _olive.OpenAsync("/w/acme/settings");
            page.QuerySelector(".alert-danger")!.TextContent.Should().Contain("Choose how many days links can work: 1 to 3650, or leave it empty for no limit.", days);
            page.QuerySelector("#max-link-days")!.GetAttribute("value").Should().Be("30", days);
        }

        await SetPolicyAsync(allowPublicLinks: true, allowGuests: true);
        (await _olive.OpenAsync("/w/acme/settings")).QuerySelector("#max-link-days")!.GetAttribute("value").Should().BeNullOrEmpty("empty is no limit");
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private async Task<JsonElement> LinkAsync(Guid guideId, object body, HttpStatusCode expected)
    {
        var response = await _ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guideId}/link", body);
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<string> RefusalAsync(Guid guideId, object body)
    {
        var response = await _ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guideId}/link", body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString()!;
    }

    private async Task SetPolicyAsync(bool allowPublicLinks, bool allowGuests, bool requirePassword = false, string? maxDays = null)
    {
        var values = new Dictionary<string, string?>();
        if (requirePassword)
        {
            values["RequirePublicLinkPassword"] = "true";
        }

        values["MaxLinkExpiryDays"] = maxDays ?? string.Empty;
        if (allowPublicLinks)
        {
            values["AllowPublicLinks"] = "true";
        }

        if (allowGuests)
        {
            values["AllowGuests"] = "true";
        }

        await _olive.OpenAsync("/w/acme/settings");
        var response = await _olive.PostAsync("/w/acme/settings?handler=Sharing", values);
        TestBrowser.IsRedirect(response.StatusCode).Should().BeTrue();
    }

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(_factory);
        TestBrowser.IsRedirect((await browser.SignInAsync(email)).StatusCode).Should().BeTrue();
        await browser.OpenAsync("/");
        return browser;
    }
}
