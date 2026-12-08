using System.Net;
using System.Text.Json;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.Web.Workspaces;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// SEC-03 (ADR 0036, gap report C13): a workspace, or the whole server, can require two-factor sign-in of everyone
/// who signs in with a password. Such a member sets it up before entering the workspace (its library, trash, admin
/// pages, guides, recordings, workspace links and API), and comes back to where they were going; their other
/// workspaces stay open. People who sign in only through an identity provider are not asked, nor are workspace API
/// keys (SEC-08), whose service accounts have no password; a personal access token works once its owner uses it.
/// </summary>
public sealed class TwoFactorRequirementTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Owner = "owner@example.com";
    private const string Ed = "ed@example.com";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 1, 4, 10, 0, 5, TimeSpan.Zero));
    private NabuAppFactory _factory = null!;
    private FakeMicrosoftAccounts _microsoft = null!;
    private TestBrowser _owner = null!;
    private TestBrowser _ed = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(_clock));
        _microsoft = _factory.UseMicrosoft();
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory);
        _ed = await _owner.AddMemberAsync(_factory, Ed, WorkspaceRole.Editor, "Ed Editor");
    }

    public async ValueTask DisposeAsync()
    {
        _ed.Dispose();
        _owner.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_member_who_signs_in_with_a_password_sets_it_up_before_entering_the_workspace()
    {
        var guide = await _factory.CreateGuideAsync(Ed, "Booking a meeting room");
        var link = await WorkspaceLinkTokenAsync(_ed, guide.Id);
        await SetUpAsync(_owner);
        var settings = await RequireAsync(_owner, true);
        settings.QuerySelector("#require-two-factor")!.HasAttribute("checked").Should().BeTrue();
        settings.QuerySelector("#members-without-two-factor")!.TextContent.Should().Contain("1 member who signs in with a password has not set it up yet.");
        (await _factory.EventsAsync("workspace.settings_changed")).Should().Contain(e => e.Contains("\"requireTwoFactor\":\"on\"", StringComparison.Ordinal));

        // Every way into Acme now leads to setting it up first, and back.
        foreach (var page in new[] { "/w/acme", "/w/acme/trash", $"/guides/{guide.Id}", $"/s/{link}" })
        {
            var response = await _ed.GetAsync(page);
            TestBrowser.Location(response).Should().Be("/Account/TwoFactor?returnUrl=" + Uri.EscapeDataString(page), $"{page} is in Acme");
        }

        TestBrowser.Location(await _ed.GetAsync("/")).Should().Be("/w/acme", "the old address still names the workspace");
        await ExpectProblemAsync(await _ed.SendJsonAsync(HttpMethod.Get, "/api/v1/guides", antiforgery: false));
        await ExpectProblemAsync(await _ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}", antiforgery: false));
        await ExpectProblemAsync(await _ed.SendJsonAsync(HttpMethod.Post, "/api/v1/recordings", new { title = "Not yet" }));
        (await _ed.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK, "their own account stays open");

        var asked = await _ed.OpenAsync("/w/acme/trash");
        _ed.PageUrl.Should().StartWith("/Account/TwoFactor");
        asked.QuerySelector("#two-factor-required")!.TextContent.Should().Contain("Acme requires two-factor sign-in of everyone who signs in with a password.");
        var done = await SetUpAsync(_ed);
        done.QuerySelector("#recovery-codes-saved")!.GetAttribute("href").Should().Be("/w/acme/trash", "they go back where they were going");

        (await _ed.GetAsync("/w/acme")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _ed.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _ed.GetAsync($"/s/{link}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _ed.SendJsonAsync(HttpMethod.Get, "/api/v1/guides", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _owner.OpenAsync("/w/acme/settings")).QuerySelector("#members-without-two-factor").Should().BeNull("everyone has set it up");

        // While it is required, it cannot be turned off, only moved to another app.
        var page2fa = await _ed.OpenAsync("/Account/TwoFactor");
        page2fa.QuerySelector("#disable-form").Should().BeNull();
        page2fa.QuerySelector("#two-factor-required-note")!.TextContent.Should().Contain("Acme requires two-factor sign-in, so it can't be turned off.");
        var refused = await _ed.PostAsync("/Account/TwoFactor?handler=Disable", new Dictionary<string, string?> { ["Password"] = AccountScenarios.Password });
        refused.StatusCode.Should().Be(HttpStatusCode.OK);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("Two-factor sign-in is required, so it can&#x27;t be turned off.");
        (await QueryAsync(db => db.Users.Where(u => u.Email == Ed).Select(u => u.TwoFactorEnabled).SingleAsync(Ct))).Should().BeTrue();
    }

    [Fact]
    public async Task Other_workspaces_stay_open()
    {
        var guide = await _factory.CreateGuideAsync(Ed, "Ordering supplies");
        await _factory.CreateOwnerOfNewWorkspaceAsync("bea@example.com", "Beta");
        var beta = await _factory.WorkspaceIdAsync("Beta");
        var acme = await _factory.WorkspaceIdAsync("Acme");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkspaceService>().AddMemberAsync(beta, await _factory.UserIdAsync(Ed), WorkspaceRole.Editor, Ct);
        }

        await QueryAsync(db => db.Workspaces.Where(w => w.Id == acme).ExecuteUpdateAsync(s => s.SetProperty(w => w.RequireTwoFactor, true), Ct));

        (await _ed.GetAsync("/w/beta")).StatusCode.Should().Be(HttpStatusCode.OK);
        TestBrowser.Location(await _ed.GetAsync("/w/acme")).Should().StartWith("/Account/TwoFactor");
        var inBeta = new Dictionary<string, string> { [CurrentWorkspace.HeaderName] = beta.ToString() };
        var inAcme = new Dictionary<string, string> { [CurrentWorkspace.HeaderName] = acme.ToString() };
        (await _ed.SendJsonAsync(HttpMethod.Get, "/api/v1/guides", antiforgery: false, headers: inBeta)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectProblemAsync(await _ed.SendJsonAsync(HttpMethod.Get, "/api/v1/guides", antiforgery: false, headers: inAcme));

        // A guide in Acme stays closed whichever workspace the request names.
        await ExpectProblemAsync(await _ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}", antiforgery: false, headers: inBeta));
        await ExpectProblemAsync(await _ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}", antiforgery: false, headers: new Dictionary<string, string> { [CurrentWorkspace.HeaderName] = Guid.NewGuid().ToString() }));

        // The old switch form works from the closed workspace too.
        await _ed.OpenAsync("/Account/Profile");
        var switched = await _ed.PostAsync("/Account/SwitchWorkspace", new Dictionary<string, string?> { ["workspaceId"] = beta.ToString() });
        TestBrowser.Location(switched).Should().Be("/w/beta");
    }

    [Fact]
    public async Task Only_someone_who_uses_it_can_require_it()
    {
        await _owner.OpenAsync("/w/acme/settings");
        await _owner.SubmitAndFollowAsync("#two-factor-form", new Dictionary<string, string?> { ["RequireTwoFactor"] = "true" });
        _owner.Messages().Should().Contain("Set up two-factor sign-in for your own account first");
        (await QueryAsync(db => db.Workspaces.Select(w => w.RequireTwoFactor).SingleAsync(Ct))).Should().BeFalse();

        await SetUpAsync(_owner);
        await RequireAsync(_owner, true);
        var off = await RequireAsync(_owner, false);
        off.QuerySelector("#require-two-factor")!.HasAttribute("checked").Should().BeFalse();
        (await _ed.GetAsync("/w/acme")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _factory.EventsAsync("workspace.settings_changed")).Should().Contain(e => e.Contains("\"requireTwoFactor\":\"off\"", StringComparison.Ordinal));

        // An Editor cannot change it at all.
        await _ed.OpenAsync("/w/acme");
        TestBrowser.Location(await _ed.PostAsync("/w/acme/settings?handler=TwoFactor", new Dictionary<string, string?> { ["RequireTwoFactor"] = "true" }))
            .Should().StartWith("/Account/AccessDenied");
        (await QueryAsync(db => db.Workspaces.Select(w => w.RequireTwoFactor).SingleAsync(Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task People_who_sign_in_only_with_a_provider_are_not_asked()
    {
        var link = await _owner.InviteAsync(_factory, "mia@example.com", WorkspaceRole.Viewer);
        using var mia = new TestBrowser(_factory);
        await mia.SignInWithMicrosoftAsync(_microsoft, FakeMicrosoftUser.In(FakeMicrosoft.Contoso, "mia@example.com", "Mia"), link);
        (await QueryAsync(db => db.Users.Where(u => u.Email == "mia@example.com").Select(u => u.PasswordHash).SingleAsync(Ct))).Should().BeNull();

        await SetUpAsync(_owner);
        var settings = await RequireAsync(_owner, true);
        settings.QuerySelector("#members-without-two-factor")!.TextContent.Should().Contain("1 member", "Ed, not Mia");

        (await mia.GetAsync("/w/acme")).StatusCode.Should().Be(HttpStatusCode.OK, "Microsoft's own sign-in protects her account");
        TestBrowser.Location(await _ed.GetAsync("/w/acme")).Should().StartWith("/Account/TwoFactor");
    }

    [Fact]
    public async Task A_personal_token_follows_its_owner_and_an_api_key_is_not_asked()
    {
        await _factory.CreateGuideAsync(Ed, "Travel expenses");
        var token = await _ed.CreateTokenAsync("Ed's script", [ApiScopes.GuidesRead]);
        await SetUpAsync(_owner);
        var key = await _owner.CreateKeyAsync("acme", "Docs sync", WorkspaceRole.Viewer, [ApiScopes.GuidesRead]);
        await RequireAsync(_owner, true);

        await ExpectProblemAsync(await _factory.ApiGetAsync(token, "/api/v1/guides"));
        (await _factory.ApiGetAsync(key, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK, "an API key's service account has no password to protect");

        await SetUpAsync(_ed);
        (await _factory.ApiGetAsync(token, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK, "its owner now uses two-factor sign-in");
    }

    [Fact]
    public async Task The_server_can_require_it_everywhere()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        factory.Settings["Authentication:LocalAccounts:Require2fa"] = "true";
        factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(_clock));
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);

        TestBrowser.Location(await owner.GetAsync("/w/acme")).Should().Be("/Account/TwoFactor?returnUrl=%2Fw%2Facme", "the first account is asked too");
        var asked = await owner.OpenAsync("/Account/TwoFactor");
        asked.QuerySelector("#two-factor-required")!.TextContent.Should().Contain("This server requires two-factor sign-in");
        await SetUpAsync(owner);
        (await owner.OpenAsync("/w/acme/settings")).QuerySelector("#two-factor-server")!.TextContent.Should().Contain("This server requires two-factor sign-in");
        (await owner.OpenAsync("/Account/TwoFactor")).QuerySelector("#disable-form").Should().BeNull();
    }

    /// <summary>Sets up an authenticator app on the two-factor page (from where the browser is, if it is there); returns the page with the recovery codes.</summary>
    private async Task<IHtmlDocument> SetUpAsync(TestBrowser browser)
    {
        if (browser.PageUrl?.StartsWith("/Account/TwoFactor", StringComparison.Ordinal) != true)
        {
            await browser.OpenAsync("/Account/TwoFactor");
        }

        var setup = await browser.SubmitAndFollowAsync("form[action*='handler=Begin']");
        var key = Totp.FromBase32(setup.QuerySelector("#authenticator-key")!.TextContent)!;
        var done = await browser.SubmitAndFollowAsync("#confirm-form", new Dictionary<string, string?>
        {
            ["Code"] = Totp.Code(key, Totp.StepAt(_clock.GetUtcNow())),
            ["Password"] = AccountScenarios.Password,
        });
        done.QuerySelectorAll("#recovery-codes .recovery-code").Should().HaveCount(10);
        return done;
    }

    /// <summary>Turns the workspace's requirement on or off from its settings page; returns the page afterwards.</summary>
    private static async Task<IHtmlDocument> RequireAsync(TestBrowser admin, bool require)
    {
        await admin.OpenAsync("/w/acme/settings");
        var page = await admin.SubmitAndFollowAsync("#two-factor-form", new Dictionary<string, string?> { ["RequireTwoFactor"] = require ? "true" : null });
        admin.Messages().Should().Contain("Settings saved.");
        return page;
    }

    private static async Task<string> WorkspaceLinkTokenAsync(TestBrowser browser, Guid guideId)
    {
        await browser.OpenAsync("/w/acme");
        var response = await browser.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guideId}/link", new { access = "Workspace" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var url = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("url").GetString()!;
        return url[(url.LastIndexOf('/') + 1)..];
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        problem.GetProperty("code").GetString().Should().Be("two_factor_required");
        problem.GetProperty("title").GetString().Should().Be("Set up two-factor sign-in first");
    }

    private Task<T> QueryAsync<T>(Func<NabuDbContext, Task<T>> query) => GuideData.QueryAsync(_factory, query);
}
