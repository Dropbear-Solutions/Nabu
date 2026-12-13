using Microsoft.Playwright;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// USR-08 (ADR 0035): the owner deactivates a member from the members page, choosing in a dialog who receives their
/// content. The member's open page is signed out on its next request; they are listed apart, and can be reactivated.
/// </summary>
public sealed class MemberDeactivationTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly TestAccount Grace = new("grace@example.com", "Correct-Horse-Battery-9", "Grace Hopper", "Analytical Engines");
    private static readonly TestAccount Linus = new("linus@example.com", "Correct-Horse-Battery-9", "Linus Torvalds", "Analytical Engines");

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
    public async Task The_owner_deactivates_a_member_who_is_signed_out_at_once_and_reactivates_them()
    {
        var server = fixture.Server;
        var owner = await LaunchAsync();
        var page = await owner.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Grace, WorkspaceRole.Editor);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Linus, WorkspaceRole.Editor);

        // Linus is signed in, in a browser of his own.
        var member = await LaunchAsync();
        var linusPage = await member.Context.NewPageAsync();
        await linusPage.GotoAsync(server.BaseUrl + "/");
        await linusPage.WaitForURLAsync(url => url.Contains("/Account/Login", StringComparison.Ordinal));
        await WebFlows.SignInAsync(linusPage, Linus);
        await Assertions.Expect(linusPage.GetByRole(AriaRole.Heading, new() { Name = Linus.WorkspaceName, Exact = true })).ToBeVisibleAsync();

        // The dialog names him, leaves him out of who can receive his content, and offers the owner first.
        await page.GotoAsync(server.BaseUrl + "/Workspace/Members");
        await page.GetByRole(AriaRole.Button, new() { Name = "Deactivate Linus Torvalds" }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Deactivate a member" });
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        await Assertions.Expect(dialog.Locator("#deactivate-member-name")).ToHaveTextAsync("Linus Torvalds");
        var receiver = dialog.GetByLabel("Give their guides and personal space to");
        await Assertions.Expect(receiver).ToBeFocusedAsync();
        await Assertions.Expect(receiver.Locator("option", new() { HasText = "Linus Torvalds" })).ToBeDisabledAsync();
        await Assertions.Expect(receiver.Locator("option:checked")).ToHaveTextAsync("Ada Lovelace (you) · ada@example.com");
        await receiver.SelectOptionAsync(new SelectOptionValue { Label = "Grace Hopper · grace@example.com" });

        // ADM-09: an owner can also erase his data in the same step; the email address to confirm shows only then.
        var erase = dialog.GetByLabel("Also erase their data");
        var confirm = dialog.GetByLabel("Type their email address to confirm");
        await Assertions.Expect(confirm).ToBeHiddenAsync();
        await erase.CheckAsync();
        await Assertions.Expect(confirm).ToBeVisibleAsync();
        await erase.UncheckAsync();
        await Assertions.Expect(confirm).ToBeHiddenAsync();
        await Browser.CaptureAsync(page, "members-deactivate-dialog");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Deactivate", Exact = true }).ClickAsync();

        await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync(
            "Linus Torvalds was deactivated and can no longer sign in, as this was their only workspace. Grace Hopper now has their guides and personal space.");
        var deactivated = page.Locator("#deactivated-members");
        await Assertions.Expect(deactivated).ToContainTextAsync("linus@example.com");
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Deactivate Linus Torvalds" })).ToHaveCountAsync(0);

        // His open page is signed out on its next request, and he cannot sign in again.
        await linusPage.ReloadAsync();
        await linusPage.WaitForURLAsync(url => url.Contains("/Account/Login", StringComparison.Ordinal));
        await WebFlows.SignInAsync(linusPage, Linus);
        await Assertions.Expect(linusPage.Locator("#account-deactivated")).ToBeVisibleAsync();

        // Reactivated (after the confirmation), he can sign in again.
        await deactivated.GetByRole(AriaRole.Button, new() { Name = "Reactivate Linus Torvalds" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("Linus Torvalds was reactivated and can sign in again.");
        await Assertions.Expect(page.Locator("#deactivated-members")).ToHaveCountAsync(0);
        await WebFlows.SignInAsync(linusPage, Linus);
        await Assertions.Expect(linusPage.GetByRole(AriaRole.Heading, new() { Name = Linus.WorkspaceName, Exact = true })).ToBeVisibleAsync();

        owner.ConsoleErrors.Should().BeEmpty();
        member.ConsoleErrors.Should().BeEmpty();
    }

    private async Task<Browser> LaunchAsync()
    {
        var browser = await Browser.LaunchAsync(withExtension: false);
        _browsers.Add(browser);
        return browser;
    }
}
