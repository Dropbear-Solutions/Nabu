using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.Web.Workspaces;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// Class fixture for USR-11: Olive owns Acme (made through set-up) and is an editor in Globex; Mallory owns Globex
/// and Ian owns Initech (both made before slugs, so they get theirs at first use). A guide of Globex's is shared
/// with Olive.
/// </summary>
public sealed class WorkspaceAddressFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Olive = "owner@example.com";
    public const string Mallory = "mallory@globex.example";
    public const string Ian = "ian@initech.example";

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public Guid Acme { get; private set; }

    public Guid Globex { get; private set; }

    public Guid Initech { get; private set; }

    public Guid OliveId { get; private set; }

    public SeededGuide AcmeGuide { get; private set; } = null!;

    public SeededGuide GlobexGuide { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        using (var owner = new TestBrowser(Factory))
        {
            await owner.SetupOwnerAsync(Factory);
        }

        await Factory.CreateOwnerOfNewWorkspaceAsync(Mallory, "Globex");
        await Factory.CreateOwnerOfNewWorkspaceAsync(Ian, "Initech");
        Acme = await Factory.WorkspaceIdAsync("Acme");
        Globex = await Factory.WorkspaceIdAsync("Globex");
        Initech = await Factory.WorkspaceIdAsync("Initech");
        OliveId = await Factory.UserIdAsync(Olive);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkspaceService>().AddMemberAsync(Globex, OliveId, WorkspaceRole.Editor, TestContext.Current.CancellationToken);
        }

        AcmeGuide = await Factory.CreateGuideAsync(Olive, "Acme handbook");
        GlobexGuide = await Factory.CreateGuideAsync(Mallory, "Globex plan");
        await Factory.ShareAsync(GlobexGuide.Id, Olive, SharePermission.Edit);
    }

    /// <summary>A new browser signed in as <paramref name="email"/>, with no current workspace remembered yet.</summary>
    public async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(Factory);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        return browser;
    }

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
}

/// <summary>
/// USR-11 (ADR 0034): library and admin pages live under <c>/w/{slug}</c>; the slug chooses the workspace and becomes
/// the current one; old addresses redirect; guide pages resolve their own workspace; and people in several workspaces
/// switch between them in the navbar.
/// </summary>
public sealed class WorkspaceAddressTests(WorkspaceAddressFixture app) : IClassFixture<WorkspaceAddressFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_workspace_made_by_an_older_server_gets_its_slug_at_its_first_use()
    {
        await app.Factory.CreateOwnerOfNewWorkspaceAsync("gavin@hooli.example", "Hooli");
        var hooli = await app.Factory.WorkspaceIdAsync("Hooli");
        (await SlugAsync(hooli)).Should().BeNull("the test data makes workspaces as a server of an earlier version would");

        using var gavin = await app.SignInAsync("gavin@hooli.example");

        TestBrowser.Location(await gavin.GetAsync("/")).Should().Be("/w/hooli");
        (await SlugAsync(hooli)).Should().Be("hooli");
    }

    [Fact]
    public async Task Each_library_and_admin_page_opens_at_its_address_in_the_workspace()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);

        (await olive.OpenAsync("/w/acme")).QuerySelector("#library-heading")!.TextContent.Should().Be("Acme");
        (await olive.OpenAsync("/w/acme?view=favourites")).QuerySelector("#library-heading")!.TextContent.Should().Contain("Favourites");
        (await olive.OpenAsync("/w/acme/trash")).QuerySelector("h1")!.TextContent.Should().Contain("Trash");
        (await olive.OpenAsync("/w/acme/members")).QuerySelector("main")!.TextContent.Should().Contain(WorkspaceAddressFixture.Olive);
        (await olive.OpenAsync("/w/acme/tags")).QuerySelector("h1")!.TextContent.Should().Contain("Tags");
        var settings = await olive.OpenAsync("/w/acme/settings");
        settings.QuerySelector<IHtmlInputElement>("input[name='Input.Name']")!.Value.Should().Be("Acme");
        settings.QuerySelector<IHtmlInputElement>("#workspace-address")!.Value.Should().Be("https://nabu.test/w/acme");
        olive.PageUrl.Should().Be("/w/acme/settings", "the page answered at its address, not through a redirect");

        // Forms post back to the address in the workspace.
        settings.QuerySelectorAll("main form[method='post']").Select(f => f.GetAttribute("action")).Should().OnlyContain(a => a!.StartsWith("/w/acme/settings?handler=", StringComparison.Ordinal));
        TestBrowser.Location(await olive.SubmitAsync("form[action*='handler=Save']", new Dictionary<string, string?> { ["Input.Name"] = "Acme" })).Should().Be("/w/acme/settings");
    }

    [Fact]
    public async Task The_slug_chooses_the_workspace_and_becomes_the_current_one()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);
        TestBrowser.Location(await olive.GetAsync("/")).Should().Be("/w/acme", "Acme is the first workspace Olive joined");

        var globex = await olive.OpenAsync("/w/globex");

        globex.QuerySelector("#library-heading")!.TextContent.Should().Be("Globex");
        globex.QuerySelector("meta[name='nabu-workspace']")!.GetAttribute("content").Should().Be(app.Globex.ToString());
        CurrentCookie(olive).Should().Be(app.Globex.ToString("N"), "the workspace in the address is remembered as the current one");
        TestBrowser.Location(await olive.GetAsync("/")).Should().Be("/w/globex");
        var guides = await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/guides", antiforgery: false);
        (await guides.Content.ReadAsStringAsync(Ct)).Should().Contain("Globex plan").And.NotContain("Acme handbook", "an API call without the header is in the current workspace");

        // Addresses are not case-sensitive.
        (await olive.OpenAsync("/w/ACME")).QuerySelector("#library-heading")!.TextContent.Should().Be("Acme");
        CurrentCookie(olive).Should().Be(app.Acme.ToString("N"));
    }

    [Fact]
    public async Task A_workspace_the_person_is_not_an_active_member_of_does_not_exist_for_them()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);

        foreach (var address in new[] { "/w/initech", "/w/initech/trash", "/w/initech/members", "/w/initech/settings?handler=TestEmailStatus", "/w/no-such-workspace", "/w/initech?folder=" + Guid.NewGuid() })
        {
            (await olive.GetAsync(address)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"Olive is not in Initech ({address})");
        }

        CurrentCookie(olive).Should().BeNull("a missing workspace is not remembered");
        (await olive.SendJsonAsync(HttpMethod.Post, "/w/initech?handler=NewGuide", antiforgery: true)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await GuideData.QueryAsync(app.Factory, db => db.Guides.CountAsync(g => g.WorkspaceId == app.Initech && g.OwnerId == app.OliveId, Ct))).Should().Be(0);

        // The "not found" page still shows Olive's own workspaces.
        var missing = await olive.GetAsync("/w/initech");
        var html = await missing.Content.ReadAsStringAsync(Ct);
        html.Should().Contain("href=\"/w/acme\"").And.NotContain("/w/initech");

        // A member who has been deactivated there is not an active member any more.
        var dee = await app.Factory.AddMemberAsync(app.Acme, "dee@example.com", WorkspaceRole.Editor);
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkspaceService>().AddMemberAsync(app.Globex, dee, WorkspaceRole.Editor, Ct);
        }

        using var deeBrowser = await app.SignInAsync("dee@example.com");
        (await deeBrowser.OpenAsync("/w/globex")).QuerySelector("#library-heading")!.TextContent.Should().Be("Globex");
        await GuideData.ExecuteAsync(app.Factory, db => db.WorkspaceMembers.Where(m => m.WorkspaceId == app.Globex && m.UserId == dee)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DeactivatedUtc, DateTime.UtcNow), Ct));
        (await deeBrowser.GetAsync("/w/globex")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        TestBrowser.Location(await deeBrowser.GetAsync("/")).Should().Be("/w/acme", "the current workspace falls back to one they are still active in");

        // Being a member is not enough for an admin page.
        TestBrowser.Location(await olive.GetAsync("/w/globex/members")).Should().StartWith("/Account/AccessDenied");
    }

    [Fact]
    public async Task Visitors_are_asked_to_sign_in_and_come_back_to_the_address()
    {
        using var visitor = new TestBrowser(app.Factory);

        TestBrowser.Location(await visitor.GetAsync("/w/acme?folder=x")).Should().Be("/Account/Login?ReturnUrl=%2Fw%2Facme%3Ffolder%3Dx");
        TestBrowser.Location(await visitor.GetAsync("/w/acme/trash")).Should().Be("/Account/Login?ReturnUrl=%2Fw%2Facme%2Ftrash");
        TestBrowser.Location(await visitor.GetAsync("/")).Should().StartWith("/Account/Login", "the home page still sends visitors to sign in");

        await visitor.OpenAsync("/Account/Login?ReturnUrl=%2Fw%2Facme%2Ftrash");
        TestBrowser.Location(await visitor.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = WorkspaceAddressFixture.Olive, ["Input.Password"] = AccountScenarios.Password }))
            .Should().Be("/w/acme/trash");
    }

    [Fact]
    public async Task Old_addresses_redirect_to_the_current_workspace_keeping_the_query_string()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);
        var folder = Guid.NewGuid();

        var redirects = new Dictionary<string, string>
        {
            ["/"] = "/w/acme",
            ["/Index"] = "/w/acme",
            [$"/?folder={folder}&sort=name"] = $"/w/acme?folder={folder}&sort=name",
            ["/?view=favourites"] = "/w/acme?view=favourites",
            ["/?q=expense%20report&status=all&updated=30&p=2"] = "/w/acme?q=expense%20report&status=all&updated=30&p=2",
            ["/?owner=" + app.OliveId + "&tag=" + folder + "&domain=example.com"] = "/w/acme?owner=" + app.OliveId + "&tag=" + folder + "&domain=example.com",
            ["/trash"] = "/w/acme/trash",
            ["/trash?after=abc"] = "/w/acme/trash?after=abc",
            ["/Workspace/Members"] = "/w/acme/members",
            ["/workspace/settings"] = "/w/acme/settings",
            ["/Workspace/Settings?handler=TestEmailStatus&token=t"] = "/w/acme/settings?handler=TestEmailStatus&token=t",
            ["/Workspace/Tags"] = "/w/acme/tags",
        };
        foreach (var (old, moved) in redirects)
        {
            var response = await olive.GetAsync(old);
            response.StatusCode.Should().Be(HttpStatusCode.Found, old);
            TestBrowser.Location(response).Should().Be(moved, old);
            response.Headers.CacheControl!.NoStore.Should().BeTrue("where an old address leads depends on the current workspace");
        }

        // The current workspace decides.
        await olive.OpenAsync("/w/globex/trash");
        TestBrowser.Location(await olive.GetAsync("/trash")).Should().Be("/w/globex/trash");
        TestBrowser.Location(await olive.GetAsync("/?folder=" + folder)).Should().Be("/w/globex?folder=" + folder);

        // Old addresses only redirect: forms are always given the new ones.
        var stale = await olive.PostAsync("/Workspace/Settings?handler=Save", new Dictionary<string, string?> { ["Input.Name"] = "Hijacked" });
        stale.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await stale.Content.ReadAsStringAsync(Ct)).Should().Contain("The form may have expired. Go back, reload the page and try again.");
        (await olive.PostAsync("/?handler=NewGuide", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await GuideData.QueryAsync(app.Factory, db => db.Workspaces.AnyAsync(w => w.Name == "Hijacked", Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task Someone_in_no_workspace_is_told_so_at_the_home_page()
    {
        var loner = await app.Factory.AddMemberAsync(app.Initech, "loner@example.com", WorkspaceRole.Viewer);
        using var browser = await app.SignInAsync("loner@example.com");
        await GuideData.ExecuteAsync(app.Factory, db => db.WorkspaceMembers.Where(m => m.UserId == loner).ExecuteDeleteAsync(Ct));

        (await browser.OpenAsync("/")).QuerySelector("main h1")!.TextContent.Should().Contain("not in a workspace");
        browser.PageUrl.Should().Be("/");
        (await browser.OpenAsync("/trash")).QuerySelector("main h1")!.TextContent.Should().Contain("not in a workspace");
        (await browser.GetAsync("/w/initech")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Links_on_library_and_admin_pages_name_their_workspace()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);

        var trash = await olive.OpenAsync("/w/globex/trash");
        Hrefs(trash, "main a").Should().Contain("/w/globex").And.NotContain(h => h.Contains("/w/acme", StringComparison.Ordinal));
        NavLink(trash, "Guides").Should().Be("/w/globex");
        trash.QuerySelector("a.navbar-brand")!.GetAttribute("href").Should().Be("/w/globex");

        var library = await olive.OpenAsync("/w/acme");
        library.QuerySelector("#all-guides-view")!.GetAttribute("href").Should().Be("/w/acme");
        library.QuerySelector("#favourites-view")!.GetAttribute("href").Should().Be("/w/acme?view=favourites");
        library.QuerySelector("#open-trash")!.GetAttribute("href").Should().Be("/w/acme/trash");
        library.QuerySelector("#library-search")!.GetAttribute("action").Should().Be("/w/acme");
        NavLink(library, "Members").Should().Be("/w/acme/members");
        NavLink(library, "Tags").Should().Be("/w/acme/tags");
        NavLink(library, "Settings").Should().Be("/w/acme/settings");
        library.QuerySelectorAll("form[action*='handler=NewGuide']").Select(f => f.GetAttribute("action")).Should().ContainSingle().Which.Should().StartWith("/w/acme?handler=NewGuide");

        // Account pages name the current workspace.
        await olive.OpenAsync("/w/globex");
        var profile = await olive.OpenAsync("/Account/Profile");
        NavLink(profile, "Guides").Should().Be("/w/globex");
        profile.QuerySelector("meta[name='nabu-workspace']")!.GetAttribute("content").Should().Be(app.Globex.ToString());
    }

    [Fact]
    public async Task Guide_pages_keep_their_addresses_and_link_to_their_own_workspace()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);
        await olive.OpenAsync("/w/acme");

        // Globex's guide, opened while Acme is the current workspace: its page is in Globex.
        var viewer = await olive.OpenAsync($"/guides/{app.GlobexGuide.Id}");
        olive.PageUrl.Should().Be($"/guides/{app.GlobexGuide.Id}");
        Hrefs(viewer, "main a").Should().Contain("/w/globex", "“All guides” goes back to the guide's own workspace");
        NavLink(viewer, "Guides").Should().Be("/w/globex");
        viewer.QuerySelector("meta[name='nabu-workspace']")!.GetAttribute("content").Should().Be(app.Globex.ToString(), "the page's scripts work in the guide's workspace");
        viewer.QuerySelector("#workspace-switcher a[aria-current='true']")!.TextContent.Trim().Should().Be("Globex");
        var editor = await olive.OpenAsync($"/guides/{app.GlobexGuide.Id}/edit");
        Hrefs(editor, "main a").Should().Contain("/w/globex");

        // Opening a guide does not change the current workspace; the address of a library does.
        CurrentCookie(olive).Should().Be(app.Acme.ToString("N"));
        TestBrowser.Location(await olive.GetAsync("/")).Should().Be("/w/acme");

        // Acme's own guide links to Acme, with its admin pages.
        var own = await olive.OpenAsync($"/guides/{app.AcmeGuide.Id}");
        Hrefs(own, "main a").Should().Contain("/w/acme");
        NavLink(own, "Settings").Should().Be("/w/acme/settings");

        // Moving a guide to the trash goes back to its workspace's library.
        var trashed = await app.Factory.CreateGuideAsync(WorkspaceAddressFixture.Mallory, "Globex leftovers");
        await app.Factory.ShareAsync(trashed.Id, WorkspaceAddressFixture.Olive, SharePermission.Edit);
        await GuideData.ExecuteAsync(app.Factory, db => db.Grants.Where(g => g.ItemId == trashed.Id).ExecuteUpdateAsync(s => s.SetProperty(g => g.Level, Nabu.Core.Permissions.AccessLevel.Manage), Ct));
        await olive.OpenAsync($"/guides/{trashed.Id}");
        TestBrowser.Location(await olive.SubmitAsync("form[action*='handler=Trash']")).Should().Be("/w/globex");
    }

    [Fact]
    public async Task People_in_several_workspaces_switch_between_them_in_the_navbar()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);

        var acme = await olive.OpenAsync("/w/acme");
        var toggle = acme.QuerySelector("#workspace-switcher-button")!;
        toggle.GetAttribute("aria-label").Should().Be("Workspace: Acme");
        toggle.GetAttribute("data-bs-toggle").Should().Be("dropdown");
        acme.QuerySelector("#workspace-switcher .dropdown-menu")!.GetAttribute("aria-labelledby").Should().Be("workspace-switcher-button");
        Switcher(acme).Should().Equal(("Acme", "/w/acme", true), ("Globex", "/w/globex", false));

        // Choosing Globex opens its library, which marks it as the current one.
        var globex = await olive.OpenAsync(Switcher(acme)[1].Href);
        globex.QuerySelector("#library-heading")!.TextContent.Should().Be("Globex");
        Switcher(globex).Should().Equal(("Acme", "/w/acme", false), ("Globex", "/w/globex", true));

        // Someone in one workspace has no switcher.
        using var mallory = await app.SignInAsync(WorkspaceAddressFixture.Mallory);
        (await mallory.OpenAsync("/")).QuerySelector("#workspace-switcher").Should().BeNull();
        mallory.PageUrl.Should().Be("/w/globex");

        // The old switch form still works, and opens the chosen library.
        await olive.OpenAsync("/w/acme");
        TestBrowser.Location(await olive.PostAsync("/Account/SwitchWorkspace", new Dictionary<string, string?> { ["workspaceId"] = app.Globex.ToString() })).Should().Be("/w/globex");
        CurrentCookie(olive).Should().Be(app.Globex.ToString("N"));
    }

    [Fact]
    public async Task Scripts_call_the_api_in_the_workspace_of_their_page()
    {
        using var olive = await app.SignInAsync(WorkspaceAddressFixture.Olive);
        await olive.OpenAsync("/w/acme");
        await olive.OpenAsync("/w/globex");

        // The Acme tab, left open, names Acme; the cookie names Globex, opened last in another tab.
        var headers = new Dictionary<string, string> { [CurrentWorkspace.HeaderName] = app.Acme.ToString() };
        var acmeGuides = await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/guides", antiforgery: false, headers: headers);
        (await acmeGuides.Content.ReadAsStringAsync(Ct)).Should().Contain("Acme handbook").And.NotContain("Globex plan");

        var script = await olive.GetAsync("/js/site.js");
        (await script.Content.ReadAsStringAsync(Ct)).Should().Contain("meta[name=\"nabu-workspace\"]").And.Contain("'X-Nabu-Workspace'");
    }

    private Task<string?> SlugAsync(Guid workspaceId) =>
        GuideData.QueryAsync(app.Factory, db => db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.Slug).SingleAsync(Ct));

    private static string? CurrentCookie(TestBrowser browser) => browser.Cookies.GetCookies(TestBrowser.BaseAddress)[CurrentWorkspace.CookieName]?.Value;

    private static List<string> Hrefs(IHtmlDocument page, string selector) =>
        [.. page.QuerySelectorAll(selector).Select(a => a.GetAttribute("href")).OfType<string>()];

    /// <summary>A link of the navbar, in it or in its Administration menu (ADR 0044).</summary>
    private static string? NavLink(IHtmlDocument page, string text) =>
        page.QuerySelectorAll("#nav-main a.nav-link, #nav-main #admin-menu a.dropdown-item").SingleOrDefault(a => a.TextContent.Trim() == text)?.GetAttribute("href");

    private static List<(string Name, string Href, bool Current)> Switcher(IHtmlDocument page) =>
        [.. page.QuerySelectorAll("#workspace-switcher a.dropdown-item").Select(a => (a.TextContent.Trim(), a.GetAttribute("href")!, a.GetAttribute("aria-current") == "true" && a.ClassList.Contains("active")))];
}
