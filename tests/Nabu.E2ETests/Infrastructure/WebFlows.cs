using Microsoft.Playwright;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>The account the tests create through the first-run setup page.</summary>
public sealed record TestAccount(string Email, string Password, string DisplayName, string WorkspaceName)
{
    public static TestAccount Owner { get; } = new("ada@example.com", "Correct-Horse-Battery-9", "Ada Lovelace", "Analytical Engines");
}

internal static class WebFlows
{
    /// <summary>First run (ADR 0003): the setup code from the server log creates the owner and their workspace.</summary>
    public static async Task CreateOwnerAsync(IPage page, NabuServer server, TestAccount account)
    {
        await page.GotoAsync(server.BaseUrl + "/");
        await page.WaitForURLAsync(url => url.Contains("/Setup", StringComparison.Ordinal));
        await page.Locator("#Input_SetupCode").FillAsync(server.SetupCode());
        await page.Locator("#Input_WorkspaceName").FillAsync(account.WorkspaceName);
        await page.Locator("#Input_DisplayName").FillAsync(account.DisplayName);
        await page.Locator("#Input_Email").FillAsync(account.Email);
        await page.Locator("#Input_Password").FillAsync(account.Password);
        await page.Locator("#Input_ConfirmPassword").FillAsync(account.Password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Create account and workspace" }).ClickAsync();
        await LibraryReadyAsync(page, account);
    }

    /// <summary>For tests that share a server: the first one to run sets it up, the others sign in.</summary>
    public static async Task CreateOwnerOrSignInAsync(IPage page, NabuServer server, TestAccount account)
    {
        await page.GotoAsync(server.BaseUrl + "/");
        await page.WaitForURLAsync(url => url.Contains("/Setup", StringComparison.Ordinal) || url.Contains("/Login", StringComparison.Ordinal));
        if (page.Url.Contains("/Setup", StringComparison.Ordinal))
        {
            await CreateOwnerAsync(page, server, account);
            return;
        }

        await SignInAsync(page, account);
        await LibraryReadyAsync(page, account);
    }

    /// <summary>
    /// The library after signing in, with its scripts run: a click's navigation shows the page before its scripts
    /// (Bootstrap's menus, the library's search) are ready, and a test that goes straight on would race them.
    /// </summary>
    private static async Task LibraryReadyAsync(IPage page, TestAccount account)
    {
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = account.WorkspaceName, Exact = true })).ToBeVisibleAsync();
        await page.WaitForLoadStateAsync(LoadState.Load);
    }

    public static async Task SignInAsync(IPage page, TestAccount account)
    {
        await page.Locator("#Input_Email").FillAsync(account.Email);
        await page.Locator("#Input_Password").FillAsync(account.Password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
    }
}
