using System.Globalization;
using Microsoft.Playwright;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// BRD-01 and BRD-04 (ADR 0066) in a real browser: once an admin chooses a colour, the workspace's buttons and links
/// wear it in a form that reads (white text on buttons, links at 4.5:1 on the light and the dark page), loaded under
/// the Content Security Policy with nothing refused.
/// </summary>
public sealed class BrandingTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private const string Colour = "#e8590c";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task The_workspace_wears_its_colour_in_a_readable_form_in_light_and_dark_mode()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await page.GotoAsync($"{server.BaseUrl}/");
        var library = page.Url.Split('?')[0].TrimEnd('/');
        await page.GotoAsync($"{library}/settings#branding");
        await page.Locator("#brand-colour").FillAsync(Colour);
        await page.Locator("#branding-form").GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Settings saved.");
        await Assertions.Expect(page.Locator("html")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("branded"));
        // The page after saving can be in the DOM before its style sheets apply; computed styles need them.
        await page.WaitForLoadStateAsync(LoadState.Load);

        // Light: buttons in the colour made dark enough for white text, links in the same.
        var accent = Branding.ReadableOnWhite(Colour);
        var button = page.Locator(".btn-primary").First;
        (await button.EvaluateAsync<string>("e => getComputedStyle(e).backgroundColor")).Should().Be(Css(accent));
        (await button.EvaluateAsync<string>("e => getComputedStyle(e).color")).Should().Be("rgb(255, 255, 255)");
        (await page.EvaluateAsync<string>("() => getComputedStyle(document.documentElement).getPropertyValue('--bs-link-color').trim()")).Should().Be(accent);
        await Browser.CaptureAsync(page, "branded-settings");

        // Dark: links lightened until they read on the dark page.
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.GotoAsync(library);
        await Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("data-bs-theme", "dark");
        var darkLink = await page.EvaluateAsync<string>("() => getComputedStyle(document.documentElement).getPropertyValue('--bs-link-color').trim()");
        darkLink.Should().Be(Branding.ReadableOnDark(Colour));
        Branding.Contrast(darkLink, Branding.DarkBackground).Should().BeGreaterThanOrEqualTo(4.5);
        await Browser.CaptureAsync(page, "branded-library-dark");

        _browser.ConsoleErrors.Should().BeEmpty("the colour comes from a style sheet of the site's own, which the policy allows");
    }

    private static string Css(string colour) => string.Create(
        CultureInfo.InvariantCulture,
        $"rgb({Convert.ToInt32(colour[1..3], 16)}, {Convert.ToInt32(colour[3..5], 16)}, {Convert.ToInt32(colour[5..7], 16)})");
}
