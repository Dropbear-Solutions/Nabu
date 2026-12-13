using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Jobs;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>Class fixture for SEC-12: email captured, the extension allowed, client addresses from a test header, an owner of "Acme".</summary>
public sealed class SessionFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Owner { get; private set; } = null!;

    public Guid OwnerId { get; private set; }

    public Guid AcmeId { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Factory.AllowExtension();
        Factory.ServiceOverrides.Add(services => services.AddSingleton<IStartupFilter, TestClientAddress>());
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory);
        OwnerId = await Factory.UserIdAsync("owner@example.com");
        AcmeId = await Factory.WorkspaceIdAsync("Acme");
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// SEC-12 (ADR 0038): sign-in sessions are kept on the server. A person sees the browsers signed in to their account
/// (which browser on which system, when, from where, this one marked) and their browser extensions, and signs any of
/// them out, or every other browser at once; that browser's next request is not signed in. Changing or resetting the
/// password and deactivating the account end sessions at once; expired sessions are cleaned up; nobody can end someone
/// else's session or extension sign-in (404).
/// </summary>
public sealed class SessionTests(SessionFixture app) : IClassFixture<SessionFixture>
{
    private const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string Firefox = "Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0";
    private const string Safari = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_person_sees_each_signed_in_browser_with_this_one_marked()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "sam@example.com", WorkspaceRole.Editor);
        using var laptop = await SignInAsync("sam@example.com", Chrome, "203.0.113.7");
        using var phone = await SignInAsync("sam@example.com", Safari, "198.51.100.4");

        var page = await laptop.OpenAsync("/Account/Sessions");

        var rows = page.QuerySelectorAll("#session-list tbody tr");
        rows.Should().HaveCount(2);
        var current = rows.Single(r => r.GetAttribute("aria-current") == "true");
        current.TextContent.Should().Contain("Chrome on Windows").And.Contain("This browser").And.Contain("203.0.113.7");
        var other = rows.Single(r => r.GetAttribute("aria-current") is null);
        other.TextContent.Should().Contain("Safari on iPhone").And.Contain("198.51.100.4").And.NotContain("This browser");

        var stored = await app.Factory.QueryAsync(db => db.UserSessions.AsNoTracking().Where(s => s.UserId == userId).ToListAsync(Ct));
        stored.Should().HaveCount(2).And.OnlyContain(s => s.ExpiresUtc > DateTime.UtcNow.AddDays(13));
        stored.Select(s => s.UserAgent).Should().BeEquivalentTo(Chrome, Safari);
    }

    [Fact]
    public async Task The_cookie_holds_only_the_session_and_the_ticket_is_protected_in_the_database()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "cora@example.com", WorkspaceRole.Viewer);
        var agent = "Mozilla/5.0 " + new string('x', 400);
        using var browser = await SignInAsync("cora@example.com", agent, "2001:db8::7");

        var session = await app.Factory.QueryAsync(db => db.UserSessions.AsNoTracking().SingleAsync(s => s.UserId == userId, Ct));
        session.UserAgent.Should().HaveLength(UserSession.UserAgentMaxLength, "the user agent is cut to 300 characters");
        session.IpAddress.Should().Be("2001:db8::7");
        System.Text.Encoding.UTF8.GetString(session.Ticket).Should().NotContain("cora@example.com", "the ticket is protected with Data Protection");

        var cookie = browser.Cookies.GetCookies(TestBrowser.BaseAddress)["__Host-nabu"]!.Value;
        cookie.Length.Should().BeLessThan(600, "the cookie carries the session's ID, not the claims");
    }

    [Fact]
    public async Task Signing_another_browser_out_ends_its_session_at_once()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "ines@example.com", WorkspaceRole.Editor);
        using var laptop = await SignInAsync("ines@example.com", Chrome, "203.0.113.8");
        using var phone = await SignInAsync("ines@example.com", Firefox, "198.51.100.8");
        (await phone.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        var phoneSession = await SessionIdAsync(userId, Firefox);

        await laptop.OpenAsync("/Account/Sessions");
        var response = await laptop.SubmitAsync($"form[action*='handler=End'][action*='{phoneSession}']");

        TestBrowser.Location(response).Should().Be("/Account/Sessions");
        (await laptop.OpenAsync("/Account/Sessions")).QuerySelectorAll("#session-list tbody tr").Should().ContainSingle();
        laptop.Messages().Should().Contain("That browser is signed out. It has to sign in again.");
        var refused = await phone.GetAsync("/Account/Profile");
        TestBrowser.Location(refused).Should().StartWith("/Account/Login");
        refused.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith("__Host-nabu=;", StringComparison.Ordinal), "the dead cookie is deleted");
        (await laptop.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Signing_out_of_every_other_browser_keeps_this_one()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "otto@example.com", WorkspaceRole.Editor);
        using var first = await SignInAsync("otto@example.com", Chrome, "203.0.113.9");
        using var second = await SignInAsync("otto@example.com", Firefox, "203.0.113.10");
        using var third = await SignInAsync("otto@example.com", Safari, "203.0.113.11");

        await first.OpenAsync("/Account/Sessions");
        await first.SubmitAndFollowAsync("#end-other-sessions");

        first.Messages().Should().Contain("Signed out of 2 other browsers.");
        TestBrowser.Location(await second.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        TestBrowser.Location(await third.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        (await first.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.QueryAsync(db => db.UserSessions.CountAsync(s => s.UserId == userId, Ct))).Should().Be(1);
        first.Page!.QuerySelector("#end-other-sessions").Should().BeNull("there is no other browser left");
    }

    [Fact]
    public async Task Signing_this_browser_out_from_the_list_signs_out_here()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "tess@example.com", WorkspaceRole.Viewer);
        using var browser = await SignInAsync("tess@example.com", Chrome, "203.0.113.12");
        var session = await SessionIdAsync(userId, Chrome);

        await browser.OpenAsync("/Account/Sessions");
        var response = await browser.SubmitAsync($"form[action*='{session}']");

        TestBrowser.Location(response).Should().Be("/Account/Login");
        (await app.Factory.QueryAsync(db => db.UserSessions.AnyAsync(s => s.UserId == userId, Ct))).Should().BeFalse();
        TestBrowser.Location(await browser.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
    }

    [Fact]
    public async Task Signing_out_ends_the_session_so_a_copy_of_the_cookie_no_longer_works()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "lou@example.com", WorkspaceRole.Viewer);
        using var browser = await SignInAsync("lou@example.com", Chrome, "203.0.113.13");
        var copied = browser.Cookies.GetCookieHeader(TestBrowser.BaseAddress);

        await browser.OpenAsync("/Account/Logout");
        await browser.SubmitAsync("main form");

        (await app.Factory.QueryAsync(db => db.UserSessions.AnyAsync(s => s.UserId == userId, Ct))).Should().BeFalse();
        TestBrowser.Location(await app.Factory.WithCookiesAsync(copied, HttpMethod.Get, "/Account/Profile")).Should().StartWith("/Account/Login");
        (await app.Factory.WithCookiesAsync(copied, HttpMethod.Get, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Changing_the_password_signs_out_every_other_browser_at_once()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "pat@example.com", WorkspaceRole.Editor);
        using var here = await SignInAsync("pat@example.com", Chrome, "203.0.113.14");
        using var there = await SignInAsync("pat@example.com", Firefox, "203.0.113.15");

        await here.OpenAsync("/Account/ChangePassword");
        var response = await here.SubmitAsync("main form", new Dictionary<string, string?>
        {
            ["Input.CurrentPassword"] = AccountScenarios.Password,
            ["Input.NewPassword"] = "Battery-Staple-77",
            ["Input.ConfirmPassword"] = "Battery-Staple-77",
        });

        response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync(Ct));
        TestBrowser.Location(await there.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login", "the other browser is signed out at once, not at its next security stamp check");
        (await here.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK, "the browser that changed it stays signed in");
        (await app.Factory.QueryAsync(db => db.UserSessions.CountAsync(s => s.UserId == userId, Ct))).Should().Be(1);
    }

    [Fact]
    public async Task Resetting_the_password_signs_out_every_browser()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "rae@example.com", WorkspaceRole.Viewer);
        using var signedIn = await SignInAsync("rae@example.com", Chrome, "203.0.113.16");
        using var visitor = new TestBrowser(app.Factory);
        await visitor.OpenAsync("/Account/ForgotPassword");
        await visitor.SubmitAsync("main form", new Dictionary<string, string?> { ["Email"] = "rae@example.com" });
        await app.Factory.RunJobsAsync();
        var link = EmailOutbox.LinkIn(app.Factory.Outbox.AllTo("rae@example.com")[^1], "/Account/ResetPassword");

        await visitor.OpenAsync(link);
        await visitor.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Input.Password"] = "Battery-Staple-78", ["Input.ConfirmPassword"] = "Battery-Staple-78" });
        visitor.Messages().Should().Contain("Your password has been changed");

        TestBrowser.Location(await signedIn.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        (await app.Factory.QueryAsync(db => db.UserSessions.AnyAsync(s => s.UserId == userId, Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task Deactivating_an_account_deletes_its_sessions()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "dov@example.com", WorkspaceRole.Editor);
        using var browser = await SignInAsync("dov@example.com", Chrome, "203.0.113.17");
        (await app.Factory.QueryAsync(db => db.UserSessions.CountAsync(s => s.UserId == userId, Ct))).Should().Be(1);

        (await app.Owner.DeactivateAsync(userId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await app.Factory.QueryAsync(db => db.UserSessions.AnyAsync(s => s.UserId == userId, Ct))).Should().BeFalse("Acme was their only workspace");
        TestBrowser.Location(await browser.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
    }

    /// <summary>SEC-12 (ADR 0075): for a lost laptop, an owner or admin ends someone's sign-ins without deactivating them.</summary>
    [Fact]
    public async Task An_admin_signs_a_member_out_of_every_browser_and_extension_and_they_can_sign_in_again()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "lux@example.com", WorkspaceRole.Editor);
        using var laptop = await SignInAsync("lux@example.com", Chrome, "203.0.113.23");
        using var phone = await SignInAsync("lux@example.com", Safari, "203.0.113.24");
        var (access, refresh) = await app.Factory.ExtensionSignInAsync(laptop);

        await app.Owner.OpenAsync("/Workspace/Members");
        (await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=SignOut']", "lux@example.com"))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("is signed out of every browser and browser extension");
        (await app.Factory.QueryAsync(db => db.UserSessions.AnyAsync(s => s.UserId == userId, Ct))).Should().BeFalse();
        TestBrowser.Location(await laptop.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        TestBrowser.Location(await phone.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        (await app.Factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.RefreshAsync(refresh)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the refresh token is revoked too");
        (await app.Factory.ExtensionStatusesAsync(userId)).Should().OnlyContain(s => s != "valid");
        var membership = await app.Factory.MembershipAsync(app.AcmeId, userId);
        membership!.DeactivatedUtc.Should().BeNull("signing out is not deactivating");
        membership.Role.Should().Be(WorkspaceRole.Editor);
        (await app.Factory.AuditAsync(userId)).Should().ContainSingle(e => e.Action == "member.signed_out")
            .Which.Should().Match<AuditRecord>(e => e.ActorUserId == app.OwnerId && e.Details["sessions"] == "2" && e.Details["role"] == "Editor");

        using var again = await SignInAsync("lux@example.com", Firefox, "203.0.113.25");
        (await again.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>SEC-12 (ADR 0075): the rules of every member change: an admin never signs an owner out, nor themselves.</summary>
    [Fact]
    public async Task An_admin_cannot_sign_out_an_owner_or_themselves()
    {
        var adminId = await app.Factory.AddMemberAsync(app.AcmeId, "ada@example.com", WorkspaceRole.Admin);
        using var admin = await SignInAsync("ada@example.com", Chrome, "203.0.113.26");
        using var owner = await SignInAsync("owner@example.com", Firefox, "203.0.113.27");

        var page = await admin.OpenAsync("/Workspace/Members");
        page.QuerySelectorAll("form[action*='handler=SignOut'] input[name=userId]").Select(i => i.GetAttribute("value"))
            .Should().NotContain([app.OwnerId.ToString(), adminId.ToString()], "the button is only next to people they can manage");
        var signOut = page.QuerySelector("form[action*='handler=Invite']")!.GetAttribute("action")!.Replace("handler=Invite", "handler=SignOut", StringComparison.Ordinal);
        (await admin.PostAsync(signOut, new Dictionary<string, string?> { ["userId"] = app.OwnerId.ToString() })).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await admin.MembersPageMessagesAsync()).Should().Contain("Only an owner can change another owner.");
        (await admin.PostAsync(signOut, new Dictionary<string, string?> { ["userId"] = adminId.ToString() })).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await admin.MembersPageMessagesAsync()).Should().Contain("To sign yourself out everywhere, use your Sessions page.");

        (await owner.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.AuditAsync(app.OwnerId)).Should().NotContain(e => e.Action == "member.signed_out");
    }

    [Fact]
    public async Task Someone_elses_session_or_extension_cannot_be_ended()
    {
        var victimId = await app.Factory.AddMemberAsync(app.AcmeId, "vic@example.com", WorkspaceRole.Editor);
        await app.Factory.AddMemberAsync(app.AcmeId, "mal@example.com", WorkspaceRole.Admin);
        using var victim = await SignInAsync("vic@example.com", Chrome, "203.0.113.18");
        using var mallory = await SignInAsync("mal@example.com", Firefox, "203.0.113.19");
        await app.Factory.ExtensionSignInAsync(victim);
        var session = await SessionIdAsync(victimId, Chrome);
        var extension = await app.Factory.QueryAsync(db => db.Database
            .SqlQuery<Guid>($"SELECT [Id] AS [Value] FROM [OpenIddictAuthorizations] WHERE [Subject] = {victimId.ToString()}")
            .SingleAsync(Ct));

        await mallory.OpenAsync("/Account/Sessions");
        (await mallory.PostAsync($"/Account/Sessions?handler=End&id={session}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await mallory.PostAsync($"/Account/Sessions?handler=SignOutExtension&id={extension}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await mallory.PostAsync($"/Account/Sessions?handler=End&id={Guid.NewGuid()}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await victim.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ExtensionStatusesAsync(victimId)).Should().Contain("valid");
    }

    [Fact]
    public async Task Signed_in_browser_extensions_are_listed_and_signed_out()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "eli@example.com", WorkspaceRole.Editor);
        using var browser = await SignInAsync("eli@example.com", Chrome, "203.0.113.20");
        var (access, refresh) = await app.Factory.ExtensionSignInAsync(browser);
        (await app.Factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        var page = await browser.OpenAsync("/Account/Sessions");
        page.QuerySelectorAll("#extension-list li").Should().ContainSingle().Which.TextContent.Should().Contain("Nabu browser extension");
        await browser.SubmitAndFollowAsync("#extension-list form");

        browser.Messages().Should().Contain("The browser extension is signed out.");
        browser.Page!.QuerySelector("#no-extensions").Should().NotBeNull();
        (await app.Factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the API checks the authorization on every request");
        var refreshed = await app.Factory.RefreshAsync(refresh);
        refreshed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refreshed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error").GetString().Should().Be("invalid_grant");
        (await app.Factory.ExtensionStatusesAsync(userId)).Should().OnlyContain(s => s != "valid");
        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK, "the browser's own session is not touched");
    }

    [Fact]
    public async Task Each_extension_sign_in_shows_its_browser_and_address_and_signs_out_alone()
    {
        // SEC-12: two laptops' extensions are two sign-ins, each with the device it came from; signing one out leaves the other.
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "ezra@example.com", WorkspaceRole.Editor);
        using var windows = await SignInAsync("ezra@example.com", Chrome, "203.0.113.40");
        using var linux = await SignInAsync("ezra@example.com", Firefox, "203.0.113.41");
        var (windowsAccess, _) = await app.Factory.ExtensionSignInAsync(windows);
        var (linuxAccess, linuxRefresh) = await app.Factory.ExtensionSignInAsync(linux);

        var page = await linux.OpenAsync("/Account/Sessions");
        var items = page.QuerySelectorAll("#extension-list li");
        items.Should().HaveCount(2);
        var onWindows = items.Single(i => i.QuerySelector(".extension-device")!.TextContent == "Chrome on Windows");
        onWindows.QuerySelector(".extension-address")!.TextContent.Should().Be("203.0.113.40");
        items.Single(i => i.QuerySelector(".extension-device")!.TextContent == "Firefox on Linux")
            .QuerySelector(".extension-address")!.TextContent.Should().Be("203.0.113.41");
        onWindows.QuerySelector("button")!.GetAttribute("aria-label").Should().Be("Sign out the browser extension on Chrome on Windows");

        await linux.SubmitAndFollowAsync($"li[data-extension-id='{onWindows.GetAttribute("data-extension-id")}'] form");

        linux.Messages().Should().Contain("The browser extension is signed out.");
        linux.Page!.QuerySelectorAll("#extension-list li").Should().ContainSingle()
            .Which.QuerySelector(".extension-device")!.TextContent.Should().Be("Firefox on Linux");
        (await app.Factory.BearerGetAsync(windowsAccess, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.BearerGetAsync(linuxAccess, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK, "the other sign-in is not touched");
        (await app.Factory.RefreshAsync(linuxRefresh)).StatusCode.Should().Be(HttpStatusCode.OK);

        // A sign-in whose tokens have all expired is over, and is no longer listed.
        var subject = userId.ToString();
        await GuideData.ExecuteAsync(app.Factory, db => db.Database.ExecuteSqlAsync(
            $"UPDATE [OpenIddictTokens] SET [ExpirationDate] = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE [Subject] = {subject}", Ct));
        (await linux.OpenAsync("/Account/Sessions")).QuerySelector("#no-extensions").Should().NotBeNull();
    }

    [Fact]
    public async Task Expired_sessions_are_deleted_by_the_hourly_clean_up()
    {
        var userId = await app.Factory.AddMemberAsync(app.AcmeId, "eve@example.com", WorkspaceRole.Viewer);
        using var expired = await SignInAsync("eve@example.com", Chrome, "203.0.113.21");
        using var current = await SignInAsync("eve@example.com", Firefox, "203.0.113.22");
        var old = await SessionIdAsync(userId, Chrome);
        await GuideData.ExecuteAsync(app.Factory, db => db.UserSessions.Where(s => s.Id == old)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.ExpiresUtc, DateTime.UtcNow.AddMinutes(-1)), Ct));

        (await current.OpenAsync("/Account/Sessions")).QuerySelectorAll("#session-list tbody tr").Should().ContainSingle("an expired session is not listed");
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<UserSessionCleanupTask>().Single().RunAsync(Ct);
        }

        (await app.Factory.QueryAsync(db => db.UserSessions.Where(s => s.UserId == userId).Select(s => s.Id).ToListAsync(Ct))).Should().NotContain(old).And.ContainSingle();
        TestBrowser.Location(await expired.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        (await current.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static Task<Guid> SessionIdAsync(NabuAppFactory factory, Guid userId, string userAgent) =>
        factory.QueryAsync(db => db.UserSessions.Where(s => s.UserId == userId && s.UserAgent == userAgent).Select(s => s.Id).SingleAsync(Ct));

    private Task<Guid> SessionIdAsync(Guid userId, string userAgent) => SessionIdAsync(app.Factory, userId, userAgent);

    /// <summary>A new browser that identifies itself as <paramref name="userAgent"/> from <paramref name="address"/>, signed in.</summary>
    private async Task<TestBrowser> SignInAsync(string email, string userAgent, string address)
    {
        var browser = new TestBrowser(app.Factory);
        browser.Client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent).Should().BeTrue();
        browser.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, address);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        return browser;
    }
}

/// <summary>SEC-12 (ADR 0038): a session's last activity and address are refreshed every five minutes at most, with a fake clock.</summary>
public sealed class SessionActivityTests(SqlServerFixture sql)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_last_activity_and_address_are_written_at_most_every_five_minutes()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(clock));
        factory.ServiceOverrides.Add(services => services.AddSingleton<IStartupFilter, TestClientAddress>());
        using var browser = new TestBrowser(factory);
        browser.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, "203.0.113.30");
        await browser.SetupOwnerAsync(factory);
        var started = clock.GetUtcNow().UtcDateTime;
        browser.Client.DefaultRequestHeaders.Remove(TestClientAddress.Header);
        browser.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, "203.0.113.31");

        clock.Advance(TimeSpan.FromMinutes(2));
        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        var early = await GuideData.QueryAsync(factory, db => db.UserSessions.AsNoTracking().SingleAsync(Ct));
        early.LastSeenUtc.Should().BeCloseTo(started, TimeSpan.FromSeconds(1), "nothing is written within five minutes");
        early.IpAddress.Should().Be("203.0.113.30");

        clock.Advance(TimeSpan.FromMinutes(4));
        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        var later = await GuideData.QueryAsync(factory, db => db.UserSessions.AsNoTracking().SingleAsync(Ct));
        later.LastSeenUtc.Should().BeCloseTo(started.AddMinutes(6), TimeSpan.FromSeconds(1));
        later.IpAddress.Should().Be("203.0.113.31");
    }
}
