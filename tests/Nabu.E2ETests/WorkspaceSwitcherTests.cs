using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Accounts;

namespace Nabu.E2ETests;

/// <summary>
/// USR-11 (ADR 0034): someone in two workspaces finds the switcher in the navbar, works it with the keyboard and opens
/// the other workspace's library at its own address. The menu stays readable in dark mode (BRD-06).
/// </summary>
public sealed class WorkspaceSwitcherTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Someone_in_two_workspaces_switches_between_them_with_the_keyboard()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);

        // A second workspace, Difference Engines, with Ada in it as an editor.
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<AccountService>().CreateFirstAccountAsync(
                "Difference Engines", "Charles Babbage", "charles@example.com", TestAccount.Owner.Password, TestContext.Current.CancellationToken);
            created.Succeeded.Should().BeTrue();
            var (ada, _) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
            var (_, difference) = await TestData.MemberAsync(server, "charles@example.com");
            await scope.ServiceProvider.GetRequiredService<WorkspaceService>().AddMemberAsync(difference, ada, WorkspaceRole.Editor, TestContext.Current.CancellationToken);
        }

        await page.GotoAsync(server.BaseUrl + "/");
        await page.WaitForURLAsync(server.BaseUrl + "/w/analytical-engines");
        var toggle = page.GetByRole(AriaRole.Button, new() { Name = "Workspace: Analytical Engines" });
        await toggle.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        var menu = page.Locator("#workspace-switcher .dropdown-menu");
        await Assertions.Expect(menu).ToBeVisibleAsync();
        await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(menu.GetByRole(AriaRole.Link, new() { Name = "Analytical Engines" })).ToHaveAttributeAsync("aria-current", "true");
        (await ContrastAsync(page, "#workspace-switcher .dropdown-item:not(.active)", "#workspace-switcher .dropdown-menu"))
            .Should().BeGreaterThanOrEqualTo(4.5, "the names are readable on the dark menu");
        await Browser.CaptureAsync(page, "workspace-switcher-dark");

        await page.Keyboard.PressAsync("ArrowDown");
        await page.Keyboard.PressAsync("ArrowDown");
        var other = menu.GetByRole(AriaRole.Link, new() { Name = "Difference Engines" });
        await Assertions.Expect(other).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");

        await page.WaitForURLAsync(server.BaseUrl + "/w/difference-engines");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Difference Engines", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Workspace: Difference Engines" })).ToBeVisibleAsync();

        // The old home page now leads to the workspace chosen last.
        await page.GotoAsync(server.BaseUrl + "/");
        await page.WaitForURLAsync(server.BaseUrl + "/w/difference-engines");

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>The WCAG contrast ratio of an element's text on the background of <paramref name="backgroundSelector"/>.</summary>
    private static async Task<double> ContrastAsync(IPage page, string textSelector, string backgroundSelector) =>
        await page.EvaluateAsync<double>(
            """
            ([textSelector, backgroundSelector]) => {
              const rgb = (colour) => {
                const canvas = document.createElement('canvas');
                canvas.width = canvas.height = 1;
                const context = canvas.getContext('2d');
                context.fillStyle = colour;
                context.fillRect(0, 0, 1, 1);
                return context.getImageData(0, 0, 1, 1).data;
              };
              const luminance = (colour) => {
                const [r, g, b] = rgb(colour);
                const linear = (c) => { c /= 255; return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4); };
                return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b);
              };
              const text = luminance(getComputedStyle(document.querySelector(textSelector)).color);
              const background = luminance(getComputedStyle(document.querySelector(backgroundSelector)).backgroundColor);
              return (Math.max(text, background) + 0.05) / (Math.min(text, background) + 0.05);
            }
            """,
            new[] { textSelector, backgroundSelector });
}
