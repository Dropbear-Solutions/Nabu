using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Workspaces;
using Nabu.Web.Accounts;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// NFR-09 (ADR 0073): a sign-in ends 30 days after it began however much it is used (ASVS 7.3.2, 10.4.8), and ending
/// sessions or creating credentials needs a sign-in from the last 15 minutes (ASVS 7.5), with a fake clock.
/// </summary>
public sealed class SessionLifetimeTests(SqlServerFixture sql)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sign_in_ends_thirty_days_after_it_began_however_much_it_is_used()
    {
        var (factory, clock) = Create();
        await using var _ = factory;
        using var browser = new TestBrowser(factory);
        await browser.SetupOwnerAsync(factory);

        // Used every ten days, the cookie's 14-day sliding expiry never runs out...
        for (var day = 10; day <= 30; day += 10)
        {
            clock.Advance(TimeSpan.FromDays(10));
            (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK, $"day {day} is within the 30 days");
        }

        // ...but 30 days after signing in, the sign-in ends: the session is gone and the browser has to sign in again.
        clock.Advance(TimeSpan.FromHours(1));
        var response = await browser.GetAsync("/Account/Profile");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        TestBrowser.Location(response).Should().StartWith("/Account/Login");
        (await GuideData.QueryAsync(factory, db => db.UserSessions.AnyAsync(Ct))).Should().BeFalse();

        TestBrowser.Location(await browser.SignInAsync("owner@example.com")).Should().Be("/");
        clock.Advance(TimeSpan.FromDays(10));
        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK, "a new sign-in starts a new 30 days");
    }

    [Fact]
    public async Task Ending_sessions_and_creating_credentials_need_a_sign_in_from_the_last_fifteen_minutes()
    {
        var (factory, clock) = Create();
        await using var _ = factory;
        using var browser = new TestBrowser(factory);
        await browser.SetupOwnerAsync(factory);
        using var laptop = new TestBrowser(factory);
        TestBrowser.Location(await laptop.SignInAsync("owner@example.com")).Should().Be("/");

        // 20 minutes later, each sensitive change goes to the sign-in page first, and nothing changes.
        clock.Advance(TimeSpan.FromMinutes(20));
        await browser.OpenAsync("/Account/Sessions");
        var refused = await browser.SubmitAsync("#end-other-sessions");
        var location = TestBrowser.Location(refused)!;
        location.Should().StartWith("/Account/Login?");
        var query = QueryHelpers.ParseQuery(new Uri("http://nabu" + location).Query);
        query["returnUrl"].ToString().Should().Be("/Account/Sessions");
        query["reauthenticate"].ToString().Should().BeEquivalentTo("true");
        (await GuideData.QueryAsync(factory, db => db.UserSessions.CountAsync(Ct))).Should().Be(2, "nothing was ended");

        await browser.OpenAsync("/Account/Tokens");
        TestBrowser.Location(await browser.SubmitAsync("#create-token", new Dictionary<string, string?> { ["Input.Name"] = "CI" }))
            .Should().StartWith("/Account/Login?returnUrl=%2FAccount%2FTokens");
        TestBrowser.Location(await browser.GetAsync("/Account/Profile?handler=DownloadData")).Should().StartWith("/Account/Login?returnUrl=%2FAccount%2FProfile");
        (await GuideData.QueryAsync(factory, db => db.ApiTokens.AnyAsync(Ct))).Should().BeFalse();

        // The sign-in page says why, with the address filled in; signing in again goes back, and the change goes through.
        var login = await browser.OpenAsync(location);
        login.QuerySelector("h1")!.TextContent.Should().Be("Sign in again");
        login.QuerySelector("#reauthenticate-message")!.TextContent.Should().Contain("sign in again before you make this change");
        login.QuerySelector("#Input_Email")!.GetAttribute("value").Should().Be("owner@example.com");
        var again = await browser.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Password"] = AccountScenarios.Password });
        TestBrowser.Location(again).Should().Be("/Account/Sessions");

        await browser.OpenAsync("/Account/Sessions");
        TestBrowser.Location(await browser.SubmitAsync("#end-other-sessions")).Should().Be("/Account/Sessions");
        (await GuideData.QueryAsync(factory, db => db.UserSessions.CountAsync(Ct))).Should().Be(1, "the laptop is signed out and this browser kept its session");
        (await laptop.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // The window counts from the latest sign-in: 16 minutes after it, the next change asks again.
        clock.Advance(TimeSpan.FromMinutes(16));
        TestBrowser.Location(await browser.GetAsync("/Account/Profile?handler=DownloadData")).Should().StartWith("/Account/Login", "the window is 15 minutes");
    }

    [Fact]
    public async Task Signing_in_again_starts_a_new_session_so_a_copy_of_the_old_cookie_stops_working()
    {
        // ASVS 7.2.4: a new session key on every sign-in, re-authentication included.
        var (factory, _) = Create();
        await using var __ = factory;
        using (var setup = new TestBrowser(factory))
        {
            await setup.SetupOwnerAsync(factory);
        }

        using var browser = new TestBrowser(factory);
        var signedIn = await browser.SignInAsync("owner@example.com");
        var oldCookie = signedIn.Headers.GetValues("Set-Cookie").Last(c => c.StartsWith("__Host-nabu=", StringComparison.Ordinal)).Split(';')[0];
        using var copy = new TestBrowser(factory);
        copy.Client.DefaultRequestHeaders.Add("Cookie", oldCookie);
        (await copy.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK, "the copy is the same session so far");
        var before = await GuideData.QueryAsync(factory, db => db.UserSessions.Select(s => s.Id).ToListAsync(Ct));

        await browser.OpenAsync("/Account/Login?returnUrl=%2FAccount%2FProfile&reauthenticate=true");
        TestBrowser.Location(await browser.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Password"] = AccountScenarios.Password }))
            .Should().Be("/Account/Profile");

        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        TestBrowser.Location(await copy.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login", "the old session ended");
        var after = await GuideData.QueryAsync(factory, db => db.UserSessions.Select(s => s.Id).ToListAsync(Ct));
        after.Should().HaveCount(2, "the setup browser's session and the new one");
        after.Except(before).Should().ContainSingle("the browser got a new session");
    }

    [Fact]
    public async Task Signing_out_tells_the_browser_to_clear_what_it_cached_and_stored()
    {
        // ASVS 14.3.1.
        var (factory, _) = Create();
        await using var __ = factory;
        using var browser = new TestBrowser(factory);
        await browser.SetupOwnerAsync(factory);
        await browser.OpenAsync("/Account/Profile");

        var response = await browser.SubmitAsync("form[action*='Logout']");

        TestBrowser.Location(response).Should().Be("/Account/Login");
        response.Headers.GetValues("Clear-Site-Data").Single().Should().Be("\"cache\", \"storage\"");

        // ASVS 3.3.1 and 3.3.3: every cookie is a __Host- cookie, the message for the next page included.
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        cookies.Should().Contain(c => c.StartsWith("__Host-nabu-td=", StringComparison.Ordinal));
        cookies.Should().OnlyContain(c => c.StartsWith("__Host-", StringComparison.Ordinal) && c.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_operator_signs_one_account_or_everyone_out_of_every_browser_and_extension()
    {
        // ASVS 7.4.5.
        var (factory, _) = Create();
        await using var __ = factory;
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var (access, refresh) = await factory.ExtensionSignInAsync(owner);
        using var laptop = new TestBrowser(factory);
        TestBrowser.Location(await laptop.SignInAsync("owner@example.com")).Should().Be("/");
        using var output = new StringWriter();

        (await SignOutCommand.RunAsync(factory.Services, ["owner@example.com", "--all"], output)).Should().Be(SignOutCommand.Usage);
        (await SignOutCommand.RunAsync(factory.Services, ["--all"], output)).Should().Be(SignOutCommand.Usage, "signing everyone out needs --yes");
        (await SignOutCommand.RunAsync(factory.Services, ["nobody@example.com"], output)).Should().Be(SignOutCommand.NotFound);
        (await SignOutCommand.RunAsync(factory.Services, ["OWNER@example.com"], output)).Should().Be(SignOutCommand.Done);

        TestBrowser.Location(await owner.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        TestBrowser.Location(await laptop.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        (await factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await factory.RefreshAsync(refresh)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        TestBrowser.Location(await owner.SignInAsync("owner@example.com")).Should().Be("/");
        (await SignOutCommand.RunAsync(factory.Services, ["--all", "--yes"], output)).Should().Be(SignOutCommand.Done);
        TestBrowser.Location(await owner.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        output.ToString().Should().Contain("Signed out 1 account from every browser and browser extension.");
    }

    [Fact]
    public async Task The_sign_in_page_without_a_sign_in_ignores_the_request_to_sign_in_again()
    {
        var (factory, _) = Create();
        await using var __ = factory;
        using (var owner = new TestBrowser(factory))
        {
            await owner.SetupOwnerAsync(factory);
        }

        using var visitor = new TestBrowser(factory);
        var page = await visitor.OpenAsync("/Account/Login?returnUrl=%2FAccount%2FSessions&reauthenticate=true");
        page.QuerySelector("h1")!.TextContent.Should().Be("Sign in to Nabu");
        page.QuerySelector("#reauthenticate-message").Should().BeNull();
    }

    [Fact]
    public async Task The_extensions_sign_in_ends_thirty_days_after_it_began_however_often_it_refreshes()
    {
        var (factory, clock) = Create();
        await using var _ = factory;
        using var browser = new TestBrowser(factory);
        await browser.SetupOwnerAsync(factory);
        var (_, refresh) = await factory.ExtensionSignInAsync(browser);

        for (var i = 0; i < 2; i++)
        {
            clock.Advance(TimeSpan.FromDays(13));
            var renewed = await factory.RefreshAsync(refresh);
            renewed.StatusCode.Should().Be(HttpStatusCode.OK, await renewed.Content.ReadAsStringAsync(Ct));
            var body = await renewed.Content.ReadFromJsonAsync<JsonElement>(Ct);
            refresh = body.TryGetProperty("refresh_token", out var next) ? next.GetString()! : refresh;
        }

        clock.Advance(TimeSpan.FromDays(5));
        var expired = await factory.RefreshAsync(refresh);
        expired.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await expired.Content.ReadFromJsonAsync<JsonElement>(Ct);
        error.GetProperty("error").GetString().Should().Be("invalid_grant");
        error.GetProperty("error_description").GetString().Should().Be("The sign-in has expired. Sign in again.");
    }

    private (NabuAppFactory Factory, FakeTimeProvider Clock) Create()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(clock));
        factory.AllowExtension();
        return (factory, clock);
    }
}
