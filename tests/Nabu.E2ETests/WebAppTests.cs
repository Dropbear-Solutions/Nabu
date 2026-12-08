using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>NFR-14: the web application in a real browser: first-run setup, sign-out and sign-in, the library, CSP.</summary>
public sealed class WebAppTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task First_run_creates_the_owner_who_can_sign_out_and_in_again()
    {
        var server = fixture.Server;
        var account = TestAccount.Owner;
        var page = await _browser.Context.NewPageAsync();

        // SEC-17 / ADR 0003: an empty server sends everyone to the setup page.
        await WebFlows.CreateOwnerAsync(page, server, account);
        await Assertions.Expect(page.GetByText($"Signed in as {account.DisplayName} (Owner)")).ToBeVisibleAsync();

        // The front-end libraries are served locally (ADR 0007), also from a fresh build: Bootstrap styles the page
        // and jQuery is loaded.
        (await page.EvaluateAsync<string>("() => getComputedStyle(document.querySelector('.navbar')).display")).Should().Be("flex");
        (await page.EvaluateAsync<bool>("() => typeof window.jQuery === 'function'")).Should().BeTrue();

        await page.GotoAsync(server.BaseUrl + "/Account/Logout");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out of Nabu" }).ClickAsync();

        // The setup page is gone once an account exists.
        await page.GotoAsync(server.BaseUrl + "/");
        await page.WaitForURLAsync(url => url.Contains("/Account/Login", StringComparison.Ordinal));

        await page.Locator("#Input_Email").FillAsync(account.Email);
        await page.Locator("#Input_Password").FillAsync("not-the-password");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".validation-summary-errors, .alert-danger").First).ToBeVisibleAsync();

        await WebFlows.SignInAsync(page, account);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = account.WorkspaceName, Exact = true })).ToBeVisibleAsync();

        // LIB-01 and EDT-03: an empty library explains how guides arrive; a manual guide opens in the editor and
        // then is listed.
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "No guides yet" })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "New manual guide" }).ClickAsync();
        await page.WaitForURLAsync(new System.Text.RegularExpressions.Regex("/guides/[0-9a-f-]{36}/edit$"));
        await Assertions.Expect(page.GetByLabel("Title", new() { Exact = true })).ToHaveValueAsync("Untitled guide");
        await Assertions.Expect(page.GetByText("This guide has no steps yet. Add one below.")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "All guides" }).ClickAsync();
        await Assertions.Expect(page.Locator("#guide-list").GetByRole(AriaRole.Link, new() { Name = "Untitled guide" })).ToBeVisibleAsync();

        // LIB-02: the library searches as you type, without reloading the page, and keeps the search in the address.
        await page.Locator("#library-q").PressSequentiallyAsync("nothing-like-this");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "No guides match your search" })).ToBeVisibleAsync();
        await page.WaitForURLAsync(new System.Text.RegularExpressions.Regex("/w/[a-z0-9-]+\\?q=nothing-like-this$"));
        await page.Locator("#library-q").FillAsync(string.Empty);
        await Assertions.Expect(page.Locator("#guide-list").GetByRole(AriaRole.Link, new() { Name = "Untitled guide" })).ToBeVisibleAsync();

        // SEC-14: the pages run under the strict CSP without violations (they would show as console errors).
        _browser.ConsoleErrors.Should().BeEmpty();
    }
}
