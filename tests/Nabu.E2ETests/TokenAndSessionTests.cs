using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// SEC-08 (ADR 0037) and SEC-12 (ADR 0038), in a real browser: a person makes a personal access token, copies it once
/// and uses it against the API (where its scopes limit it) until they revoke it; then, signed in on two browsers, they
/// sign the other one out from their list of signed-in devices, and its next page load asks it to sign in.
/// </summary>
public sealed class TokenAndSessionTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private readonly List<Browser> _browsers = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers)
        {
            await browser.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_token_made_on_its_page_works_against_the_API_and_another_browser_is_signed_out_from_the_sessions_page()
    {
        var server = fixture.Server;
        var laptop = await LaunchAsync();
        await laptop.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new() { Origin = server.BaseUrl });
        var page = await laptop.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);

        // The token page, from the user menu: a token that can read guides, for 30 days.
        await OpenUserMenuItemAsync(page, "Personal access tokens");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Personal access tokens", Level = 1 })).ToBeVisibleAsync();
        await page.GetByLabel("Name", new() { Exact = true }).FillAsync("Nightly export");
        await Assertions.Expect(page.GetByRole(AriaRole.Checkbox, new() { Name = "guides:read" })).ToBeCheckedAsync();
        await page.GetByLabel("Expires after").SelectOptionAsync(new SelectOptionValue { Label = "30 days" });
        await page.GetByRole(AriaRole.Button, new() { Name = "Create token" }).ClickAsync();

        // Shown once, with a copy button.
        var shown = page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Your new token “Nightly export”" });
        await Assertions.Expect(shown).ToBeVisibleAsync();
        var token = await page.GetByLabel("New token").InputValueAsync();
        token.Should().StartWith("nabu_pat_").And.HaveLength(52);
        await shown.GetByRole(AriaRole.Button, new() { Name = "Copy" }).ClickAsync();
        await Assertions.Expect(shown).ToContainTextAsync("Copied. Keep it somewhere safe.");
        (await page.EvaluateAsync<string>("() => navigator.clipboard.readText()")).Should().Be(token);
        await Browser.CaptureAsync(page, "personal-access-token");
        await page.GotoAsync(server.BaseUrl + "/Account/Tokens");
        await Assertions.Expect(page.GetByLabel("New token")).ToHaveCountAsync(0);
        (await page.ContentAsync()).Should().NotContain(token[13..], "a token is shown only once");
        await Assertions.Expect(page.Locator("#token-list")).ToContainTextAsync(token[..13]);

        // The token alone, with no sign-in cookie, reads the API as its person and nothing more.
        using var playwright = await Playwright.CreateAsync();
        var api = await playwright.APIRequest.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        var me = await api.GetAsync(server.BaseUrl + "/api/v1/me", WithToken(token));
        me.Status.Should().Be(200, await me.TextAsync());
        (await me.JsonAsync())!.Value.GetProperty("displayName").GetString().Should().Be(TestAccount.Owner.DisplayName);
        (await api.GetAsync(server.BaseUrl + "/api/v1/guides", WithToken(token))).Status.Should().Be(200);
        var write = WithToken(token);
        write.DataObject = new { title = "Not with a read-only token" };
        (await api.PostAsync(server.BaseUrl + "/api/v1/guides", write)).Status.Should().Be(403);
        (await api.GetAsync(server.BaseUrl + "/Account/Tokens", WithToken(token, redirects: false))).Status.Should().Be(302, "tokens never open pages");

        // Revoked (after the confirmation), it stops working at once.
        await page.GetByRole(AriaRole.Button, new() { Name = "Revoke the token Nightly export" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("The token is revoked.");
        (await api.GetAsync(server.BaseUrl + "/api/v1/me", WithToken(token))).Status.Should().Be(401);
        await api.DisposeAsync();

        // Signed in on a second browser too.
        var phone = await LaunchAsync();
        var phonePage = await phone.Context.NewPageAsync();
        await phonePage.GotoAsync(server.BaseUrl + "/Account/Login");
        await WebFlows.SignInAsync(phonePage, TestAccount.Owner);
        await Assertions.Expect(phonePage.GetByRole(AriaRole.Heading, new() { Name = TestAccount.Owner.WorkspaceName, Exact = true })).ToBeVisibleAsync();

        // The laptop lists both, this one marked, and signs the other out.
        await OpenUserMenuItemAsync(page, "Signed-in devices");
        var sessions = page.Locator("#session-list tbody tr");
        await Assertions.Expect(sessions).ToHaveCountAsync(2);
        await Assertions.Expect(sessions.Filter(new() { HasText = "This browser" })).ToHaveCountAsync(1);
        await Assertions.Expect(sessions.First).ToContainTextAsync("Chrome on Linux");
        await Browser.CaptureAsync(page, "signed-in-devices");
        await sessions.Filter(new() { HasNotText = "This browser" }).GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("That browser is signed out.");
        await Assertions.Expect(sessions).ToHaveCountAsync(1);

        // The other browser's next page asks it to sign in; this one is still signed in.
        await phonePage.ReloadAsync();
        await phonePage.WaitForURLAsync(url => url.Contains("/Account/Login", StringComparison.Ordinal));
        await page.ReloadAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Signed-in devices", Level = 1 })).ToBeVisibleAsync();

        laptop.ConsoleErrors.Should().BeEmpty();
        phone.ConsoleErrors.Should().BeEmpty();
    }

    private static APIRequestContextOptions WithToken(string token, bool redirects = true) => new()
    {
        Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        IgnoreHTTPSErrors = true,
        MaxRedirects = redirects ? null : 0,
    };

    private static async Task OpenUserMenuItemAsync(IPage page, string item)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = TestAccount.Owner.DisplayName }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = item }).ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
    }

    private async Task<Browser> LaunchAsync()
    {
        var browser = await Browser.LaunchAsync(withExtension: false);
        _browsers.Add(browser);
        return browser;
    }
}
