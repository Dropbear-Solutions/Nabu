using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Comments;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.E2ETests;

/// <summary>
/// COL-06 and COL-05 in a real browser: the bell counts a new mention as soon as it is made (pushed over SignalR, whose
/// script the bell loads itself on pages that have none), lists it and marks everything read; and a guide's owner
/// gives the guide to a colleague from its share dialog.
/// </summary>
public sealed class NotificationTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly TestAccount Grace = new("grace@example.com", "Correct-Horse-Battery-9", "Grace Hopper", "Analytical Engines");

    private Browser _browser = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task The_bell_counts_a_new_mention_at_once_lists_it_and_marks_everything_read()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Grace, WorkspaceRole.Editor);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email, "Difference engine notes");

        // The profile page loads no SignalR of its own: the bell does.
        await page.GotoAsync(server.BaseUrl + "/Account/Profile");
        await Assertions.Expect(page.Locator("#notification-bell")).ToHaveAttributeAsync("data-connected", "true");
        await Assertions.Expect(page.Locator("#notification-badge")).ToBeHiddenAsync();

        // Grace mentions Ada: the count arrives without reloading the page, and is read out.
        var comment = await MentionAsync(server, guide, Grace.Email, TestAccount.Owner.Email, "Shall we print the tables?");
        await Assertions.Expect(page.Locator("#notification-badge")).ToHaveTextAsync("1");
        await Assertions.Expect(page.Locator("#notification-count-text")).ToHaveTextAsync("1 unread notification");
        await Assertions.Expect(page.Locator("#notification-announcer")).ToHaveTextAsync("1 unread notification");

        // The menu lists it, unread, with the comment's text and a link to the comment.
        await page.Locator("#notification-bell-button").ClickAsync();
        var item = page.Locator("#notification-list .notification-item");
        await Assertions.Expect(item).ToHaveCountAsync(1);
        await Assertions.Expect(item).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("is-unread"));
        await Assertions.Expect(item).ToContainTextAsync("Grace Hopper mentioned you in a comment on “Difference engine notes”");
        await Assertions.Expect(item).ToContainTextAsync("Shall we print the tables? @Ada Lovelace");
        await Assertions.Expect(item.Locator("a.notification-link")).ToHaveAttributeAsync("href", $"/guides/{guide}#comment-{comment}");
        await Browser.CaptureAsync(page, "notification-bell");

        await page.Locator("#notification-read-all").ClickAsync();
        await Assertions.Expect(page.Locator("#notification-badge")).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator("#notification-list .notification-item.is-unread")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("#notification-count-text")).ToHaveTextAsync("No unread notifications");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task An_owner_gives_a_guide_to_a_colleague_from_the_share_dialog()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Grace, WorkspaceRole.Editor);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email, "Bernoulli numbers");

        await page.GotoAsync($"{server.BaseUrl}/guides/{guide}");
        await page.Locator("#share-guide").ClickAsync();
        var dialog = page.Locator("#share-dialog");
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Transfer ownership" }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-owner-panel")).ToBeVisibleAsync();
        await dialog.Locator("#share-owner-search").PressSequentiallyAsync("grace");
        await dialog.GetByLabel($"{Grace.DisplayName} ({Grace.Email})").CheckAsync();
        await Browser.CaptureAsync(page, "share-dialog-transfer");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Transfer", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync($"{Grace.DisplayName} is now the owner of this guide.");
        await Assertions.Expect(dialog.Locator(".share-owner")).ToContainTextAsync(Grace.DisplayName);
        await Browser.CaptureAsync(page, "share-dialog-transferred");

        // Closing the dialog reloads the page, which reflects what Ada may do now (she is the workspace's owner).
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.Load);
        await Assertions.Expect(page.Locator("#share-guide")).ToBeVisibleAsync();
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var (grace, _) = await TestData.MemberAsync(server, Grace.Email);
            (await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Guides.Where(g => g.Id == guide).Select(g => g.OwnerId).SingleAsync(Ct)).Should().Be(grace);
        }

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>A one-step guide in the owner's personal space.</summary>
    private static async Task<Guid> SeedGuideAsync(NabuServer server, string ownerEmail, string title)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, ownerEmail);
        await using var scope = server.Services.CreateAsyncScope();
        var now = DateTime.UtcNow;
        var guide = new Guide
        {
            WorkspaceId = workspace,
            OwnerId = owner,
            FolderId = await scope.ServiceProvider.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, Ct),
            Title = title,
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 0,
            ActionType = StepActionType.Manual,
            InstructionHtml = "<p>Set the cards.</p>",
            InstructionText = "Set the cards.",
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        await db.SaveChangesAsync(Ct);
        return guide.Id;
    }

    /// <summary>
    /// A comment by <paramref name="authorEmail"/> mentioning <paramref name="mentionedEmail"/>, with its event, as the
    /// comment service writes them (COL-01 and COL-02 are built on their own). The server's worker delivers the event.
    /// </summary>
    private static async Task<Guid> MentionAsync(NabuServer server, Guid guideId, string authorEmail, string mentionedEmail, string text)
    {
        var (author, workspace) = await TestData.MemberAsync(server, authorEmail);
        var (mentioned, _) = await TestData.MemberAsync(server, mentionedEmail);
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var name = await db.Users.Where(u => u.Id == mentioned).Select(u => u.DisplayName).SingleAsync(Ct);
        var comment = new Comment
        {
            WorkspaceId = workspace,
            ItemType = ItemType.Guide,
            ItemId = guideId,
            AuthorId = author,
            Body = text + " " + MarkdownLite.Mention(mentioned, name),
            CreatedUtc = DateTime.UtcNow,
        };
        db.Comments.Add(comment);
        db.CommentMentions.Add(new CommentMention { CommentId = comment.Id, UserId = mentioned });
        scope.ServiceProvider.GetRequiredService<IDomainEvents>().Raise(
            new CommentAdded(comment.Id, nameof(ItemType.Guide), guideId, null, null, author, [mentioned]) { WorkspaceId = workspace, ActorUserId = author });
        await db.SaveChangesAsync(Ct);
        return comment.Id;
    }
}
