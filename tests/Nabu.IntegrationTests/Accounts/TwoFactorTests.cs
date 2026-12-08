using System.Net;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// SEC-03 (ADR 0036): two-factor sign-in with an authenticator app. Setting it up needs the password and a code from
/// the app; signing in then needs a code (each accepted once), unless this browser is remembered; recovery codes work
/// once each; wrong codes count towards lockout (SEC-11); turning it off needs the password. The clock is fake, so
/// the codes are exact.
/// </summary>
public sealed class TwoFactorTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Owner = "owner@example.com";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 1, 4, 10, 0, 5, TimeSpan.Zero));
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;
    private byte[] _key = [];
    private List<string> _recoveryCodes = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(_clock));
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Setting_up_needs_the_password_and_a_code_from_the_app()
    {
        (await _owner.OpenAsync("/Account/Profile")).QuerySelector("#two-factor-status")!.TextContent.Should().Contain("Two-factor sign-in is off.");
        await _owner.OpenAsync("/Account/TwoFactor");
        var setup = await _owner.SubmitAndFollowAsync("form[action*='handler=Begin']");
        setup.QuerySelector(".authenticator-qr svg").Should().NotBeNull("the QR code is drawn on the page");
        setup.QuerySelector(".authenticator-qr")!.GetAttribute("aria-label").Should().NotBeNullOrEmpty();
        _key = Totp.FromBase32(setup.QuerySelector("#authenticator-key")!.TextContent)!;
        _key.Should().HaveCount(20);

        var wrongPassword = await _owner.SubmitAndFollowAsync("#confirm-form", new Dictionary<string, string?> { ["Code"] = CodeNow(), ["Password"] = "not-my-password" });
        _owner.Messages().Should().Contain("Your password is not right.");
        wrongPassword.QuerySelector("#authenticator-key").Should().NotBeNull("the set-up stays open");
        await _owner.SubmitAndFollowAsync("#confirm-form", new Dictionary<string, string?> { ["Code"] = "000000", ["Password"] = AccountScenarios.Password });
        _owner.Messages().Should().Contain("That code is not right");

        var done = await _owner.SubmitAndFollowAsync("#confirm-form", new Dictionary<string, string?> { ["Code"] = CodeNow(), ["Password"] = AccountScenarios.Password });
        done.QuerySelector("#two-factor-done")!.TextContent.Should().Contain("Two-factor sign-in is on.");
        _recoveryCodes = [.. done.QuerySelectorAll("#recovery-codes .recovery-code").Select(c => c.TextContent.Trim())];
        _recoveryCodes.Should().HaveCount(10).And.OnlyHaveUniqueItems();
        (await _factory.EventsAsync("user.two_factor_changed")).Should().ContainSingle().Which.Should().Contain("\"change\":\"enabled\"");

        // Stored encrypted, never as the key or the codes themselves.
        var stored = await _factory.QueryAsync(db => db.UserTokens.Select(t => t.Value).ToListAsync(Ct));
        stored.Should().NotContain(v => v != null && (v.Contains(_recoveryCodes[0], StringComparison.Ordinal) || v.Contains(setup.QuerySelector("#authenticator-key")!.TextContent.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal)));
        (await _owner.OpenAsync("/Account/TwoFactor")).QuerySelector("#recovery-codes-left")!.TextContent.Should().Contain("10 recovery codes left.");
    }

    [Fact]
    public async Task Signing_in_then_needs_a_code_which_works_once()
    {
        await EnableAsync();
        _clock.Advance(TimeSpan.FromSeconds(30));

        using var browser = new TestBrowser(_factory);
        var page = await PasswordAsync(browser, "/Account/Profile");
        await browser.SubmitAndFollowAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = "123456" });
        browser.Messages().Should().Contain("That code is not right, or it was already used.");
        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.Redirect, "not signed in yet");

        page = await browser.OpenAsync(browser.PageUrl!);
        var signedIn = await browser.SubmitAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = CodeNow() });
        TestBrowser.Location(signedIn).Should().Be("/Account/Profile", "the address asked for at first is kept");
        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);

        // The same code, seen over a shoulder, does not work a second time.
        using var thief = new TestBrowser(_factory);
        await PasswordAsync(thief);
        await thief.SubmitAndFollowAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = CodeNow() });
        thief.Messages().Should().Contain("already used");

        (await _factory.EventsAsync("user.signed_in")).Select(Method).Should().Contain("password+authenticator");
        (await _factory.EventsAsync("user.sign_in_failed")).Select(Method).Should().Equal(["password+authenticator", "password+authenticator"], "the right password alone is not a failure");
    }

    [Fact]
    public async Task A_remembered_browser_skips_the_code_until_it_is_forgotten()
    {
        await EnableAsync();
        _clock.Advance(TimeSpan.FromSeconds(30));
        using var browser = new TestBrowser(_factory);
        await PasswordAsync(browser);
        TestBrowser.Location(await browser.SubmitAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = CodeNow(), ["RememberBrowser"] = "true" })).Should().NotContain("LoginWith2fa");
        browser.Cookies.GetCookies(TestBrowser.BaseAddress).Should().ContainSingle(c => c.Name == "__Host-nabu-2fa-remember")
            .Which.Should().Match<System.Net.Cookie>(c => c.Secure && c.HttpOnly && c.Path == "/", "it lets this browser skip the code, so it is as strict as the sign-in cookie");

        await SignOutAsync(browser);
        TestBrowser.Location(await browser.SignInAsync(Owner)).Should().NotContain("LoginWith2fa", "this browser is remembered");

        await browser.OpenAsync("/Account/TwoFactor");
        await browser.SubmitAsync("form[action*='handler=ForgetBrowser']");
        await SignOutAsync(browser);
        TestBrowser.Location(await browser.SignInAsync(Owner)).Should().Contain("/Account/LoginWith2fa");
    }

    [Fact]
    public async Task Each_recovery_code_signs_in_once()
    {
        await EnableAsync();
        using var browser = new TestBrowser(_factory);
        await PasswordAsync(browser);
        await browser.OpenAsync(browser.Page!.QuerySelector("#use-recovery-code")!.GetAttribute("href")!);
        var signedIn = await browser.SubmitAsync("#recovery-code-form", new Dictionary<string, string?> { ["RecoveryCode"] = _recoveryCodes[3].ToLowerInvariant() });
        TestBrowser.IsRedirect(signedIn.StatusCode).Should().BeTrue();
        (await browser.OpenAsync(TestBrowser.Location(signedIn))).QuerySelector(".alert")!.TextContent.Should().Contain("recovery code");
        (await _factory.EventsAsync("user.recovery_code_used")).Should().ContainSingle().Which.Should().Contain("\"left\":\"9\"");

        using var again = new TestBrowser(_factory);
        await PasswordAsync(again);
        await again.OpenAsync(again.Page!.QuerySelector("#use-recovery-code")!.GetAttribute("href")!);
        await again.SubmitAndFollowAsync("#recovery-code-form", new Dictionary<string, string?> { ["RecoveryCode"] = _recoveryCodes[3] });
        again.Messages().Should().Contain("That recovery code is not right, or it was already used.");
    }

    [Fact]
    public async Task Wrong_codes_lock_the_account_like_wrong_passwords()
    {
        await EnableAsync();
        _clock.Advance(TimeSpan.FromSeconds(30));
        using var browser = new TestBrowser(_factory);
        await PasswordAsync(browser);
        for (var attempt = 0; attempt < 10 && !browser.Messages().Contains("Too many wrong codes", StringComparison.Ordinal); attempt++)
        {
            await browser.SubmitAndFollowAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = "000000" });
        }

        browser.Messages().Should().Contain("Too many wrong codes");
        await browser.SubmitAndFollowAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = CodeNow() });
        browser.Messages().Should().Contain("Too many wrong codes", "even the right code waits for the lockout to end");
        (await _factory.EventsAsync("user.sign_in_failed")).Should().Contain(e => e.Contains("locked_out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Turning_it_off_needs_the_password()
    {
        await EnableAsync();
        await _owner.OpenAsync("/Account/TwoFactor");
        await _owner.SubmitAndFollowAsync("#disable-form", new Dictionary<string, string?> { ["Password"] = "wrong" });
        _owner.Messages().Should().Contain("Your password is not right.");

        // New recovery codes replace the old ones, with the password too.
        await _owner.OpenAsync("/Account/TwoFactor");
        var codes = await _owner.SubmitAndFollowAsync("#recovery-codes-form", new Dictionary<string, string?> { ["Password"] = AccountScenarios.Password });
        var fresh = codes.QuerySelectorAll("#recovery-codes .recovery-code").Select(c => c.TextContent.Trim()).ToList();
        fresh.Should().HaveCount(10).And.NotIntersectWith(_recoveryCodes);

        await _owner.OpenAsync("/Account/TwoFactor");
        var off = await _owner.SubmitAndFollowAsync("#disable-form", new Dictionary<string, string?> { ["Password"] = AccountScenarios.Password });
        off.QuerySelector("#two-factor-disabled").Should().NotBeNull();
        (await _factory.EventsAsync("user.two_factor_changed")).Should().Contain(e => e.Contains("\"change\":\"disabled\"", StringComparison.Ordinal));

        using var browser = new TestBrowser(_factory);
        TestBrowser.Location(await browser.SignInAsync(Owner)).Should().NotContain("LoginWith2fa");
    }

    [Fact]
    public async Task The_operator_can_turn_it_off_for_someone_who_lost_their_phone_and_codes()
    {
        await EnableAsync();
        var output = new StringWriter();
        (await Nabu.Web.Accounts.TwoFactorReset.RunAsync(_factory.Services, "OWNER@example.com", output)).Should().Be(Nabu.Web.Accounts.TwoFactorReset.Done);
        output.ToString().Should().Contain("Two-factor sign-in is off for owner@example.com");
        (await _factory.EventsAsync("user.two_factor_changed")).Should().Contain(e => e.Contains("\"change\":\"reset_by_operator\"", StringComparison.Ordinal));

        using var browser = new TestBrowser(_factory);
        TestBrowser.Location(await browser.SignInAsync(Owner)).Should().NotContain("LoginWith2fa", "the password alone signs in again");
        TestBrowser.Location(await _owner.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login", "the owner's sessions end at once");

        (await Nabu.Web.Accounts.TwoFactorReset.RunAsync(_factory.Services, "nobody@example.com", output)).Should().Be(Nabu.Web.Accounts.TwoFactorReset.NotFound);
        (await Nabu.Web.Accounts.TwoFactorReset.RunAsync(_factory.Services, null, output)).Should().Be(Nabu.Web.Accounts.TwoFactorReset.Usage);
    }

    [Fact]
    public async Task The_second_step_cannot_be_reached_without_the_password()
    {
        using var stranger = new TestBrowser(_factory);
        TestBrowser.Location(await stranger.GetAsync("/Account/LoginWith2fa")).Should().StartWith("/Account/Login");
        TestBrowser.Location(await stranger.GetAsync("/Account/LoginWithRecoveryCode")).Should().StartWith("/Account/Login");
        TestBrowser.Location(await stranger.GetAsync("/Account/TwoFactor")).Should().StartWith("/Account/Login", "managing it needs a signed-in person");
    }

    [Fact]
    public async Task Signing_in_again_before_a_sensitive_change_asks_for_the_code_too()
    {
        // NFR-09 (ADR 0073, ASVS 7.5): the owner signed in a while ago; ending another session sends them through the
        // whole sign-in again, second step included, and back to the page.
        await EnableAsync();
        using var laptop = new TestBrowser(_factory);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await PasswordAsync(laptop);
        TestBrowser.Location(await laptop.SubmitAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = CodeNow() })).Should().Be("/");

        _clock.Advance(TimeSpan.FromMinutes(20));
        await _owner.OpenAsync("/Account/Sessions");
        var signInAgain = TestBrowser.Location(await _owner.SubmitAsync("#end-other-sessions"));
        signInAgain.Should().StartWith("/Account/Login?");
        await _owner.OpenAsync(signInAgain);
        var password = await _owner.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Password"] = AccountScenarios.Password });
        TestBrowser.Location(password).Should().StartWith("/Account/LoginWith2fa");
        await _owner.OpenAsync(TestBrowser.Location(password));
        TestBrowser.Location(await _owner.SubmitAsync("#two-factor-form", new Dictionary<string, string?> { ["Code"] = CodeNow() })).Should().Be("/Account/Sessions");

        await _owner.OpenAsync("/Account/Sessions");
        TestBrowser.Location(await _owner.SubmitAsync("#end-other-sessions")).Should().Be("/Account/Sessions");
        (await laptop.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.Redirect, "the laptop was signed out");
        (await _owner.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>Turns two-factor sign-in on for the owner through the page, keeping the key and the recovery codes.</summary>
    private async Task EnableAsync()
    {
        await _owner.OpenAsync("/Account/TwoFactor");
        var setup = await _owner.SubmitAndFollowAsync("form[action*='handler=Begin']");
        _key = Totp.FromBase32(setup.QuerySelector("#authenticator-key")!.TextContent)!;
        var done = await _owner.SubmitAndFollowAsync("#confirm-form", new Dictionary<string, string?> { ["Code"] = CodeNow(), ["Password"] = AccountScenarios.Password });
        _recoveryCodes = [.. done.QuerySelectorAll("#recovery-codes .recovery-code").Select(c => c.TextContent.Trim())];
        _recoveryCodes.Should().HaveCount(10);
    }

    /// <summary>Signs in with the password and lands on the second step.</summary>
    private static async Task<IHtmlDocument> PasswordAsync(TestBrowser browser, string? returnUrl = null)
    {
        await browser.OpenAsync(returnUrl is null ? "/Account/Login" : "/Account/Login?ReturnUrl=" + Uri.EscapeDataString(returnUrl));
        var response = await browser.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = Owner, ["Input.Password"] = AccountScenarios.Password });
        TestBrowser.Location(response).Should().StartWith("/Account/LoginWith2fa");
        return await browser.OpenAsync(TestBrowser.Location(response));
    }

    private static async Task SignOutAsync(TestBrowser browser)
    {
        await browser.OpenAsync("/Account/Logout");
        await browser.SubmitAsync("main form");
    }

    private string CodeNow() => Totp.Code(_key, Totp.StepAt(_clock.GetUtcNow()));

    /// <summary>The sign-in method an audit event records.</summary>
    private static string Method(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("method").GetString()!;
}
