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
/// COL-01 to COL-03 (ADR 0040) in a real browser: Cora, who may comment, opens the comments of a step, mentions Vic by
/// typing "@vi" and picking him with the keyboard, and posts; the counts on the step and the toolbar follow. Vic, who may
/// only read, sees the thread and no way to write. Cora resolves the thread, and it moves to "Resolved".
/// </summary>
public sealed class CommentTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly TestAccount Cora = new("cora@example.com", "Correct-Horse-Battery-9", "Cora Commenter", "Analytical Engines");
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
    public async Task People_comment_on_a_step_mention_a_colleague_and_resolve_the_thread()
    {
        var server = fixture.Server;
        var owner = await LaunchAsync();
        var ownerPage = await owner.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(ownerPage, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Cora, WorkspaceRole.Editor);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Vic, WorkspaceRole.Viewer);
        var guideId = await SeedGuideAsync(server, "Booking a meeting room");

        // Cora comments on step 1 and mentions Vic.
        var coraBrowser = await LaunchAsync();
        var cora = await coraBrowser.Context.NewPageAsync();
        await cora.GotoAsync(server.BaseUrl + "/Account/Login");
        await WebFlows.SignInAsync(cora, Cora);
        await cora.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        var stepButton = cora.Locator("#step-1 .step-comments-button");
        await stepButton.ClickAsync();
        var panel = cora.Locator("#comments-panel");
        await Assertions.Expect(panel).ToBeVisibleAsync();
        await Assertions.Expect(panel.Locator("#comment-form-label")).ToHaveTextAsync("Add a comment on step 1");
        await Assertions.Expect(panel.Locator("#comments-empty")).ToBeVisibleAsync();
        var box = panel.Locator("#comment-body");
        await box.PressSequentiallyAsync("Is this still right, @vi");
        await Assertions.Expect(panel.GetByRole(AriaRole.Option, new() { Name = "Vic Viewer" })).ToBeVisibleAsync();
        await box.PressAsync("Enter");
        await Assertions.Expect(box).ToHaveValueAsync("Is this still right, @Vic Viewer ");
        await box.PressSequentiallyAsync("?");
        await panel.GetByRole(AriaRole.Button, new() { Name = "Comment", Exact = true }).ClickAsync();
        var thread = panel.Locator(".comment-thread");
        await Assertions.Expect(thread).ToHaveCountAsync(1);
        await Assertions.Expect(thread.Locator(".comment-body .mention")).ToHaveTextAsync("@Vic Viewer");
        await Assertions.Expect(thread).ToContainTextAsync("On step 1");
        await Assertions.Expect(box).ToHaveValueAsync(string.Empty);
        await Assertions.Expect(panel.Locator("#comments-notice")).ToBeHiddenAsync();
        await Assertions.Expect(stepButton.Locator(".count")).ToHaveTextAsync("1");
        await Assertions.Expect(cora.Locator("#comment-count")).ToHaveTextAsync("1");
        await Browser.CaptureAsync(cora, "comments");
        coraBrowser.ConsoleErrors.Should().BeEmpty();

        // Vic reads it, and cannot write or resolve.
        var vicBrowser = await LaunchAsync();
        var vic = await vicBrowser.Context.NewPageAsync();
        await vic.GotoAsync(server.BaseUrl + "/Account/Login");
        await WebFlows.SignInAsync(vic, Vic);
        await vic.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await Assertions.Expect(vic.Locator("#comment-count")).ToHaveTextAsync("1");
        await vic.Locator("#open-comments").ClickAsync();
        var vicPanel = vic.Locator("#comments-panel");
        await Assertions.Expect(vicPanel.Locator(".comment-thread")).ToContainTextAsync("Is this still right, @Vic Viewer ?");
        await Assertions.Expect(vicPanel.Locator("#comment-form")).ToHaveCountAsync(0);
        await Assertions.Expect(vicPanel.Locator("#comments-read-only")).ToBeVisibleAsync();
        await Assertions.Expect(vicPanel.GetByRole(AriaRole.Button, new() { Name = "Resolve" })).ToHaveCountAsync(0);
        vicBrowser.ConsoleErrors.Should().BeEmpty();

        // Cora resolves it: it leaves the open list and shows under "Resolved".
        await thread.GetByRole(AriaRole.Button, new() { Name = "Resolve" }).ClickAsync();
        await Assertions.Expect(panel.Locator(".comment-thread")).ToHaveCountAsync(0);
        await Assertions.Expect(cora.Locator("#comment-count")).ToBeHiddenAsync();
        await panel.Locator("label[for='comment-status-resolved']").ClickAsync();
        await Assertions.Expect(panel.Locator(".comment-thread")).ToContainTextAsync("Resolved by Cora Commenter");
        coraBrowser.ConsoleErrors.Should().BeEmpty();
    }

    private async Task<Browser> LaunchAsync()
    {
        var browser = await Browser.LaunchAsync(withExtension: false);
        _browsers.Add(browser);
        return browser;
    }

    /// <summary>A two-step guide of the owner's in a folder everyone can read, which Cora may comment on.</summary>
    private static async Task<Guid> SeedGuideAsync(NabuServer server, string title)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
        var (cora, _) = await TestData.MemberAsync(server, Cora.Email);
        await using var scope = server.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<FolderCommands>()
            .CreateAsync(workspace, owner, WorkspaceRole.Owner, parentId: null, "Facilities", TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = created.FolderId!.Value, Title = title, Status = GuideStatus.Published, CreatedUtc = now, UpdatedUtc = now };
        foreach (var (text, order) in new[] { ("Open the room calendar.", 0), ("Choose a free slot.", 1) })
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
        db.Grants.Add(new Grant
        {
            WorkspaceId = workspace,
            ItemType = ItemType.Guide,
            ItemId = guide.Id,
            PrincipalType = PrincipalType.User,
            PrincipalId = cora,
            Level = AccessLevel.Comment,
            CreatedByUserId = owner,
            CreatedUtc = now,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return guide.Id;
    }
}
