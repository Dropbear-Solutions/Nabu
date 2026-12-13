using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;

namespace Nabu.E2ETests;

/// <summary>
/// USR-05, USR-06 and USR-07 in a real browser: the owner makes a team on the Teams page, gives it Edit on a Restricted
/// folder through the folder's share dialog, and gives a guest "Can comment" (the most a guest can have). The team's
/// member then finds the folder in her tree; the guest sees its guide under "Shared with you" and no folders at all.
/// </summary>
public sealed class TeamSharingTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly TestAccount Grace = new("grace@example.com", "Correct-Horse-Battery-9", "Grace Hopper", "Analytical Engines");
    private static readonly TestAccount Gus = new("gus@partner.example", "Correct-Horse-Battery-9", "Gus Partner", "Analytical Engines");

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
    public async Task A_team_given_a_restricted_folder_opens_it_and_a_guest_sees_only_what_is_shared_with_them()
    {
        var server = fixture.Server;
        var owner = await LaunchAsync();
        var page = await owner.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Grace, WorkspaceRole.Editor);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Gus, WorkspaceRole.Guest);
        var board = await SeedRestrictedFolderAsync(server, TestAccount.Owner.Email, "Board", "Approving the budget");

        // USR-05: a team with Grace in it.
        await page.GotoAsync(server.BaseUrl + "/Workspace/Teams");
        await page.Locator("#team-name").FillAsync("Leaders");
        await page.Locator("#team-create").GetByRole(AriaRole.Button, new() { Name = "Create" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert")).ToContainTextAsync("Team created.");
        var team = page.Locator("[data-team-id]", new() { HasText = "Leaders" });
        await team.GetByLabel("Add someone to Leaders").SelectOptionAsync(new SelectOptionValue { Label = $"{Grace.DisplayName} ({Grace.Email})" });
        await team.GetByRole(AriaRole.Button, new() { Name = "Add to team" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert")).ToContainTextAsync("Added to the team.");
        await Assertions.Expect(page.Locator("[data-team-id]", new() { HasText = "Leaders" })).ToContainTextAsync(Grace.Email);
        await Browser.CaptureAsync(page, "teams");

        // USR-06: the folder's share dialog gives the team Edit...
        await page.GotoAsync($"{server.BaseUrl}/?folder={board}");
        await page.Locator("#folder-actions-button").ClickAsync();
        await page.Locator("#share-folder").ClickAsync();
        var dialog = page.Locator("#folder-share-dialog");
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await Assertions.Expect(dialog.Locator(".share-person", new() { HasText = TestAccount.Owner.DisplayName }).Locator("select"))
            .ToHaveValueAsync("Manage", new() { Timeout = 5000 });
        await dialog.Locator("#folder-share-person").PressSequentiallyAsync("lead");
        await dialog.GetByRole(AriaRole.Option, new() { Name = "Leaders" }).ClickAsync();
        await dialog.Locator("#folder-share-permission").SelectOptionAsync("Edit");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Share", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#folder-share-status")).ToHaveTextAsync("Shared with Leaders.");
        await Assertions.Expect(dialog.Locator(".share-team", new() { HasText = "Leaders" }).Locator("select")).ToHaveValueAsync("Edit");

        // ...and the guest at most "Can comment", picked with the keyboard.
        await dialog.Locator("#folder-share-person").PressSequentiallyAsync("gus");
        await Assertions.Expect(dialog.Locator("#folder-share-suggestions .share-suggestion")).ToHaveCountAsync(1);
        await Assertions.Expect(dialog.GetByRole(AriaRole.Option, new() { Name = Gus.DisplayName })).ToBeVisibleAsync();
        await dialog.Locator("#folder-share-person").PressAsync("ArrowDown");
        await dialog.Locator("#folder-share-person").PressAsync("Enter");
        await Assertions.Expect(dialog.Locator("#folder-share-permission option[value='Edit']")).ToBeDisabledAsync();
        await Assertions.Expect(dialog.Locator("#folder-share-permission option[value='Manage']")).ToBeDisabledAsync();
        await dialog.Locator("#folder-share-permission").SelectOptionAsync("Comment");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Share", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#folder-share-status")).ToHaveTextAsync($"Shared with {Gus.DisplayName}.");
        await Assertions.Expect(dialog.Locator(".share-person", new() { HasText = Gus.DisplayName }).Locator("select")).ToHaveValueAsync("Comment");
        await Browser.CaptureAsync(page, "folder-share-dialog");

        // Reopened, the dialog lists the team and the guest, after the folder's creator (given Manage when it was made).
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await page.Locator("#folder-actions-button").ClickAsync();
        await page.Locator("#share-folder").ClickAsync();
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await Assertions.Expect(dialog.Locator(".share-team")).ToHaveCountAsync(1);
        await Assertions.Expect(dialog.Locator(".share-person")).ToHaveCountAsync(2);
        owner.ConsoleErrors.Should().BeEmpty();

        // Grace, in the team, finds the Restricted folder in her tree and opens its guide.
        var colleague = await LaunchAsync();
        var gracePage = await colleague.Context.NewPageAsync();
        await gracePage.GotoAsync(server.BaseUrl + "/Account/Login");
        await WebFlows.SignInAsync(gracePage, Grace);
        await Assertions.Expect(gracePage.Locator("#folder-tree .jstree-anchor", new() { HasText = "Board" })).ToBeVisibleAsync();
        await gracePage.Locator("#folder-tree .jstree-anchor", new() { HasText = "Board" }).ClickAsync();
        await Assertions.Expect(gracePage.Locator("#library-heading")).ToContainTextAsync("Board");
        await Assertions.Expect(gracePage.Locator("#library-heading")).ToContainTextAsync("Restricted");
        await Assertions.Expect(gracePage.Locator(".guide-card", new() { HasText = "Approving the budget" })).ToBeVisibleAsync();
        colleague.ConsoleErrors.Should().BeEmpty();

        // Gus, a guest, lands on "Shared with you" (v0.5 acceptance criterion 3): the guide, and no folders. The
        // library answers 404.
        var guest = await LaunchAsync();
        var gusPage = await guest.Context.NewPageAsync();
        await gusPage.GotoAsync(server.BaseUrl + "/Account/Login");
        await WebFlows.SignInAsync(gusPage, Gus);
        await gusPage.WaitForURLAsync(new System.Text.RegularExpressions.Regex("/w/[a-z0-9-]+/shared$"));
        var shared = gusPage.Url;
        await Assertions.Expect(gusPage.Locator("#shared-heading")).ToContainTextAsync("Shared with you");
        await Assertions.Expect(gusPage.Locator("#nav-shared")).ToHaveAttributeAsync("aria-current", "page");
        await Assertions.Expect(gusPage.Locator("#guest-note")).ToBeVisibleAsync();
        await Assertions.Expect(gusPage.Locator("#folder-tree")).ToHaveCountAsync(0);
        await Assertions.Expect(gusPage.Locator(".guide-card", new() { HasText = "Approving the budget" })).ToBeVisibleAsync();
        await Browser.CaptureAsync(gusPage, "guest-library");

        // ADR 0067: the page passes axe in light and dark mode.
        var problems = new System.Text.StringBuilder();
        foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
        {
            await gusPage.EmulateMediaAsync(new() { ColorScheme = scheme });
            await AccessibilityTests.CheckAsync(gusPage, shared, problems, scheme);
        }

        problems.ToString().Should().BeEmpty();
        var library = shared[..^"/shared".Length];
        (await gusPage.GotoAsync(library))!.Status.Should().Be(404, "Guests have no library");
        (await gusPage.GotoAsync($"{library}?folder={board}"))!.Status.Should().Be(404, "Guests never browse folders");
        (await gusPage.GotoAsync($"{library}/members"))!.Status.Should().Be(404, "nor see the member list");
        guest.ConsoleErrors.Where(e => !e.Contains("404", StringComparison.Ordinal)).Should().BeEmpty();
    }

    private async Task<Browser> LaunchAsync()
    {
        var browser = await Browser.LaunchAsync(withExtension: false);
        _browsers.Add(browser);
        return browser;
    }

    /// <summary>A Restricted folder made by the account, with a one-step guide of theirs in it.</summary>
    private static async Task<Guid> SeedRestrictedFolderAsync(NabuServer server, string ownerEmail, string name, string title)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, ownerEmail);
        await using var scope = server.Services.CreateAsyncScope();
        var folders = scope.ServiceProvider.GetRequiredService<FolderCommands>();
        var created = await folders.CreateAsync(workspace, owner, WorkspaceRole.Owner, parentId: null, name, TestContext.Current.CancellationToken);
        var folderId = created.FolderId!.Value;
        (await folders.SetRestrictedAsync(owner, folderId, restricted: true, TestContext.Current.CancellationToken)).Outcome.Should().Be(LibraryOutcome.Done);

        var now = DateTime.UtcNow;
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folderId, Title = title, Status = GuideStatus.Published, CreatedUtc = now, UpdatedUtc = now };
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 0,
            ActionType = StepActionType.Manual,
            InstructionHtml = "<p>Read the proposal.</p>",
            InstructionText = "Read the proposal.",
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return folderId;
    }
}
