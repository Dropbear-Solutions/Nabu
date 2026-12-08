using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// BRD-06 (ADR 0030): in a real browser, pages follow the device's dark setting before they are painted, a choice in
/// the user menu overrides the device, and "match device" follows the device as it changes.
/// </summary>
public sealed class ColourModeTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Pages_follow_a_dark_device_until_the_person_chooses_otherwise()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });

        // A visitor, then a new account: both follow the device.
        await page.GotoAsync(server.BaseUrl + "/Account/Login");
        await ExpectThemeAsync(page, "dark");
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await ExpectThemeAsync(page, "dark");
        (await BackgroundLuminanceAsync(page, "body")).Should().BeLessThan(0.2, "a dark page has a dark background");

        // Every kind of page, including the editor with its rich-text toolbar.
        await page.GetByRole(AriaRole.Button, new() { Name = "New manual guide" }).ClickAsync();
        await page.WaitForURLAsync(new System.Text.RegularExpressions.Regex("/guides/[0-9a-f-]{36}/edit$"));
        await page.GetByRole(AriaRole.Button, new() { Name = "Add step" }).ClickAsync();
        await page.Locator(".step-card .ql-editor").First.ClickAsync();
        await ExpectThemeAsync(page, "dark");
        var stroke = await page.EvaluateAsync<string>("() => getComputedStyle(document.querySelector('.ql-toolbar .ql-stroke')).stroke");
        (await LuminanceAsync(page, stroke)).Should().BeGreaterThan(0.5, "the toolbar's icons stay visible on a dark background");
        await Browser.CaptureAsync(page, "dark-editor");
        var editor = page.Url;
        foreach (var (path, name) in new[] { ("/", "library"), (editor.Replace("/edit", string.Empty, StringComparison.Ordinal), "viewer"), ("/Account/Profile", "profile"), ("/Workspace/Members", "members"), ("/Workspace/Settings", "settings"), ("/Workspace/Dashboard", "dashboard"), ("/Workspace/Audit", "audit") })
        {
            await page.GotoAsync(path.StartsWith("http", StringComparison.Ordinal) ? path : server.BaseUrl + path);
            await ExpectThemeAsync(page, "dark");
            await Browser.CaptureAsync(page, "dark-" + name);
        }

        // Light, chosen in the user menu, wins over the dark device.
        await ChooseAsync(page, "Light");
        await ExpectThemeAsync(page, "light");
        (await BackgroundLuminanceAsync(page, "body")).Should().BeGreaterThan(0.8);

        // "Match device" follows the device, also when it changes while the page is open.
        await ChooseAsync(page, "Match device");
        await ExpectThemeAsync(page, "dark");
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
        await ExpectThemeAsync(page, "light");

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    private static async Task ChooseAsync(IPage page, string mode)
    {
        await page.Locator(".navbar .dropdown-toggle").Last.ClickAsync();
        await page.Locator("#colour-mode-form").GetByRole(AriaRole.Button, new() { Name = mode, Exact = true }).ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
    }

    private static Task ExpectThemeAsync(IPage page, string theme) =>
        Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("data-bs-theme", theme);

    private static async Task<double> BackgroundLuminanceAsync(IPage page, string selector) =>
        await LuminanceAsync(page, await page.EvaluateAsync<string>($"() => getComputedStyle(document.querySelector('{selector}')).backgroundColor"));

    /// <summary>The relative luminance (0 black to 1 white) of a CSS colour as the browser computes it.</summary>
    private static async Task<double> LuminanceAsync(IPage page, string colour) =>
        await page.EvaluateAsync<double>(
            """
            (colour) => {
              const canvas = document.createElement('canvas');
              canvas.width = canvas.height = 1;
              const context = canvas.getContext('2d');
              context.fillStyle = colour;
              context.fillRect(0, 0, 1, 1);
              const [r, g, b] = context.getImageData(0, 0, 1, 1).data;
              const linear = (c) => { c /= 255; return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4); };
              return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b);
            }
            """,
            colour);
}
