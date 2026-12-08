using System.Net;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Accounts;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Theming;

/// <summary>
/// BRD-06 (ADR 0030): every page carries the person's colour mode for theme.js, which applies it before painting;
/// people choose light, dark or their device's setting in the user menu. Visitors follow their device.
/// </summary>
public sealed class ColourModeTests(SqlServerFixture sql)
{
    private const string Owner = "owner@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Visitors_and_new_accounts_follow_their_device_and_a_choice_applies_on_every_page()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        using var browser = new TestBrowser(factory);

        var login = await browser.OpenAsync("/Account/Login");
        login.DocumentElement.GetAttribute("data-colour-mode").Should().Be("system");
        login.Head!.QuerySelector("script[src*='/js/theme']").Should().NotBeNull("theme.js runs before the page is painted");

        (await browser.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var library = await browser.OpenAsync("/?q=expenses");
        library.DocumentElement.GetAttribute("data-colour-mode").Should().Be("system", "a new account follows its device");

        // Dark, chosen in the user menu, from the page it was chosen on.
        var chosen = await browser.SubmitAsync("#colour-mode-form", new Dictionary<string, string?> { ["mode"] = "Dark" });
        chosen.StatusCode.Should().Be(HttpStatusCode.Redirect);
        TestBrowser.Location(chosen).Should().Be("/w/acme?q=expenses");
        var dark = await browser.OpenAsync("/Account/Profile");
        dark.DocumentElement.GetAttribute("data-colour-mode").Should().Be("dark");
        dark.DocumentElement.GetAttribute("data-bs-theme").Should().Be("dark", "a fixed choice needs no script to apply");
        dark.QuerySelector("#colour-mode-form button[value='Dark']")!.GetAttribute("aria-pressed").Should().Be("true");
        (await GuideData.QueryAsync(factory, db => db.Users.SingleAsync(u => u.Email == Owner, Ct))).ColourMode.Should().Be(ColourMode.Dark);
    }

    [Fact]
    public async Task Only_known_modes_and_local_return_addresses_are_accepted()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        using var browser = new TestBrowser(factory);
        (await browser.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        await browser.OpenAsync("/");

        (await browser.PostAsync("/Account/ColourMode", new Dictionary<string, string?> { ["mode"] = "7" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var away = await browser.PostAsync("/Account/ColourMode", new Dictionary<string, string?> { ["mode"] = "Light", ["returnUrl"] = "https://evil.example/" });
        TestBrowser.Location(away).Should().Be("/");

        using var visitor = new TestBrowser(factory);
        var anonymous = await visitor.GetAsync("/Account/ColourMode");
        TestBrowser.IsRedirect(anonymous.StatusCode).Should().BeTrue();
        TestBrowser.Location(anonymous).Should().Contain("/Account/Login");
    }
}
