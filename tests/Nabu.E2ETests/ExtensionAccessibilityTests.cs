using System.Text;
using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// A11Y-01 (ADR 0067), v1.0 acceptance 12: the extension's own pages (the popup, the settings page and the side panel),
/// before and after it is connected to a server, in light and in dark mode, pass axe-core's WCAG 2.2 AA rules as the
/// web app's pages do (<see cref="AccessibilityTests"/>). Playwright cannot open the browser's popup or side panel, so
/// their pages are opened in a tab, as the other extension tests do.
/// </summary>
public sealed class ExtensionAccessibilityTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string Origin = "https://orders.e2e.test";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{Origin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = "<!doctype html><html lang=\"en\"><head><title>Orders</title></head><body><h1>Orders</h1></body></html>" }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task The_popup_the_settings_and_the_side_panel_meet_WCAG_2_2_AA_in_light_and_dark_mode()
    {
        var problems = new StringBuilder();
        var page = await _browser.Context.NewPageAsync();
        string[] pages = ["popup/popup.html", "options/options.html", "sidepanel/sidepanel.html"];

        async Task CheckAllAsync(string state)
        {
            foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
            {
                await page.EmulateMediaAsync(new() { ColorScheme = scheme });
                foreach (var path in pages)
                {
                    await page.GotoAsync(_browser.ExtensionUrl(path));
                    await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
                    await AccessibilityTests.RecordAsync(page, $"{path} ({state})", problems, scheme);
                }
            }
        }

        await CheckAllAsync("not connected");

        await ExtensionFlows.ConnectAsync(_browser, fixture.Server, TestAccount.Owner);
        var site = await _browser.Context.NewPageAsync();
        await site.GotoAsync($"{Origin}/orders/12");
        await site.BringToFrontAsync();
        await CheckAllAsync("connected");

        problems.ToString().Should().BeEmpty("the extension's pages must pass the WCAG 2.2 AA rules of axe-core");
    }
}
