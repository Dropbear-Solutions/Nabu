using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;

namespace Nabu.E2ETests;

/// <summary>
/// COL-04 (ADR 0058), v1.0 acceptance criterion 5 in real browsers: the owner makes a folder require two approvals,
/// then sends a guide in it to Grace and Hal for review from the editor. Vic, who can only read, has nothing to read
/// until the second approval publishes it; after a change sent for review again, Vic keeps the published version while
/// the draft is reviewed, and gets the new one with the second approval.
/// </summary>
public sealed class ApprovalTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly TestAccount Grace = new("grace@example.com", "Correct-Horse-Battery-9", "Grace Reviewer", "Analytical Engines");
    private static readonly TestAccount Hal = new("hal@example.com", "Correct-Horse-Battery-9", "Hal Reviewer", "Analytical Engines");
    private static readonly TestAccount Vic = new("vic@example.com", "Correct-Horse-Battery-9", "Vic Viewer", "Analytical Engines");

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
    public async Task In_a_folder_requiring_two_approvals_readers_keep_the_published_version_until_the_second_approval()
    {
        var server = fixture.Server;
        var owner = await PageAsync(server, TestAccount.Owner, create: true);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Grace, WorkspaceRole.Editor);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Hal, WorkspaceRole.Editor);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Vic, WorkspaceRole.Viewer);
        var (folderId, guideId) = await SeedAsync(server);

        // The owner makes the folder require two approvals.
        await owner.GotoAsync($"{server.BaseUrl}/?folder={folderId}");
        await owner.Locator("#folder-actions-button").ClickAsync();
        await owner.GetByRole(AriaRole.Button, new() { Name = "Approvals" }).ClickAsync();
        var dialog = owner.GetByRole(AriaRole.Dialog, new() { Name = "Approvals" });
        await dialog.GetByLabel("Before readers get a change to a guide in this folder").SelectOptionAsync("2");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(owner.Locator(".toast")).ToContainTextAsync("The folder now requires approvals.");

        // Vic has nothing to read yet.
        var vic = await PageAsync(server, Vic);
        await vic.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await Assertions.Expect(vic.Locator("#not-published")).ToContainTextAsync("Not published yet");

        // The owner sends the guide to Grace and Hal from the editor.
        await owner.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
        await Assertions.Expect(owner.Locator("#guide-status option[value='Published']")).ToBeDisabledAsync();
        await SendForReviewAsync(owner, "Please check the steps.");
        var panel = owner.Locator("#review-panel");
        await Assertions.Expect(panel.Locator("#review-open-title")).ToHaveTextAsync("Version 1 in review");
        await Assertions.Expect(panel.Locator("#review-open-meta")).ToContainTextAsync("0 of 2 approvals");
        await Assertions.Expect(owner.Locator("#guide-status")).ToHaveValueAsync("InReview");
        await Browser.CaptureAsync(owner, "editor-review-panel");

        // Grace approves: one approval is not enough.
        var grace = await PageAsync(server, Grace);
        await ApproveAsync(grace, server, guideId, "Approved.");
        await vic.ReloadAsync();
        await Assertions.Expect(vic.Locator("#not-published")).ToBeVisibleAsync();

        // Hal's approval publishes it for Vic.
        var hal = await PageAsync(server, Hal);
        await ApproveAsync(hal, server, guideId, "Approved. Readers now see version 1.");
        await vic.ReloadAsync();
        await Assertions.Expect(vic.Locator("#guide-title")).ToHaveTextAsync("Desk booking");
        await Assertions.Expect(vic.Locator(".guide-step").First).ToContainTextAsync("Open the booking page.");

        // The owner changes the guide and sends it again: Vic keeps the published version while it is reviewed.
        await owner.ReloadAsync();
        var first = owner.Locator(".step-card").First.Locator(".ql-editor");
        await first.ClickAsync();
        await owner.Keyboard.PressAsync("ControlOrMeta+A");
        await owner.Keyboard.TypeAsync("Open the new booking page.");
        await Assertions.Expect(owner.Locator("#save-status")).ToHaveAttributeAsync("data-state", "saved");
        await owner.ReloadAsync();
        await SendForReviewAsync(owner, null);
        await Assertions.Expect(owner.Locator("#review-panel #review-open-title")).ToHaveTextAsync("Version 2 in review");
        await vic.ReloadAsync();
        await Assertions.Expect(vic.Locator(".guide-step").First).ToContainTextAsync("Open the booking page.");
        await ApproveAsync(hal, server, guideId, "Approved.");
        await vic.ReloadAsync();
        await Assertions.Expect(vic.Locator(".guide-step").First).ToContainTextAsync("Open the booking page.");
        await Assertions.Expect(vic.Locator(".guide-step").First).Not.ToContainTextAsync("new booking page");

        // Grace's approval is the second: Vic gets the new version.
        await ApproveAsync(grace, server, guideId, "Approved. Readers now see version 2.");
        await vic.ReloadAsync();
        await Assertions.Expect(vic.Locator(".guide-step").First).ToContainTextAsync("Open the new booking page.");
        await Browser.CaptureAsync(vic, "viewer-published-version");

        // The owner sees the guide as it is, with what readers see.
        await owner.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await Assertions.Expect(owner.Locator("#published-notice")).ToContainTextAsync("readers see version 2");
        foreach (var browser in _browsers)
        {
            browser.ConsoleErrors.Should().BeEmpty();
        }
    }

    private static async Task SendForReviewAsync(IPage page, string? message)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Review" }).ClickAsync();
        var panel = page.Locator("#review-panel");
        await Assertions.Expect(panel.GetByRole(AriaRole.Heading, new() { Name = "Review and publishing" })).ToBeVisibleAsync();
        await Assertions.Expect(panel.Locator("#review-policy")).ToHaveTextAsync("This guide's folder requires 2 approvals before readers get a change.");
        await panel.GetByLabel("Grace Reviewer (grace@example.com)").CheckAsync();
        await panel.GetByLabel("Hal Reviewer (hal@example.com)").CheckAsync();
        if (message is not null)
        {
            await panel.GetByLabel("Message (optional)").FillAsync(message);
        }

        await panel.GetByRole(AriaRole.Button, new() { Name = "Send for review" }).Last.ClickAsync();
        await Assertions.Expect(panel.Locator("#review-announcer")).ToHaveTextAsync("The guide was sent for review.");
    }

    private static async Task ApproveAsync(IPage page, NabuServer server, Guid guideId, string announced)
    {
        // A notification about a review opens the editor at #review (a fresh page: the same address with only its
        // hash changed would not load again).
        await page.GotoAsync("about:blank");
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit#review");
        var panel = page.Locator("#review-panel");
        await Assertions.Expect(panel.Locator("#review-decision")).ToBeVisibleAsync();
        await panel.GetByRole(AriaRole.Button, new() { Name = "Approve" }).ClickAsync();
        await Assertions.Expect(panel.Locator("#review-announcer")).ToHaveTextAsync(announced);
    }

    private async Task<IPage> PageAsync(NabuServer server, TestAccount account, bool create = false)
    {
        var browser = await Browser.LaunchAsync(withExtension: false);
        _browsers.Add(browser);
        var page = await browser.Context.NewPageAsync();
        if (create)
        {
            await WebFlows.CreateOwnerOrSignInAsync(page, server, account);
        }
        else
        {
            await page.GotoAsync(server.BaseUrl + "/Account/Login");
            await WebFlows.SignInAsync(page, account);
        }

        return page;
    }

    /// <summary>A shared folder with a guide of the owner's in it, which Grace and Hal can edit; Vic reads it by default.</summary>
    private static async Task<(Guid Folder, Guid Guide)> SeedAsync(NabuServer server)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
        await using var scope = server.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<FolderCommands>()
            .CreateAsync(workspace, owner, WorkspaceRole.Owner, parentId: null, "Office handbook", TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = created.FolderId!.Value, Title = "Desk booking", CreatedUtc = now, UpdatedUtc = now };
        foreach (var (text, order) in new[] { ("Open the booking page.", 0), ("Choose a free desk.", 1) })
        {
            guide.Steps.Add(new Step
            {
                GuideId = guide.Id,
                SortOrder = order,
                ActionType = StepActionType.Manual,
                InstructionHtml = $"<p>{text}</p>",
                InstructionText = text,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        foreach (var reviewer in new[] { Grace, Hal })
        {
            var (id, _) = await TestData.MemberAsync(server, reviewer.Email);
            db.Grants.Add(new Grant
            {
                WorkspaceId = workspace,
                ItemType = ItemType.Guide,
                ItemId = guide.Id,
                PrincipalType = PrincipalType.User,
                PrincipalId = id,
                Level = AccessLevel.Edit,
                CreatedByUserId = owner,
                CreatedUtc = now,
            });
        }

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (created.FolderId!.Value, guide.Id);
    }
}
