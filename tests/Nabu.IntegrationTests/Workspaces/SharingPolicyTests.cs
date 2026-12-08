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

    private async Task SetPolicyAsync(bool allowPublicLinks, bool allowGuests)
    {
        var values = new Dictionary<string, string?>();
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
