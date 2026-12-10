using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.E2ETests;

/// <summary>
/// LIB-03, LIB-05, LIB-07, LIB-08: in a real browser the folder tree opens folders by mouse and keyboard; folders are
/// made, renamed, moved and deleted (with Undo) through the folder menu; a guide is dragged onto a folder; the star
/// marks a favourite; and the filters change the results without reloading the page.
/// </summary>
public sealed partial class LibraryTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Folders_favourites_and_filters_work_in_the_browser()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await SeedAsync(server, TestAccount.Owner.Email, "Quarterly report", GuideStatus.Published);
        await SeedAsync(server, TestAccount.Owner.Email, "Old memo", GuideStatus.Archived);
        await page.GotoAsync(server.BaseUrl + "/");
        await Assertions.Expect(page.Locator("#folder-tree.jstree")).ToBeVisibleAsync();

        // A folder at the top level, then one inside it, through the dialog.
        await page.GetByRole(AriaRole.Button, new() { Name = "New folder at the top level" }).ClickAsync();
        await page.Locator("#folder-name").FillAsync("Finance");
        await page.Locator("#folder-name-form").GetByRole(AriaRole.Button, new() { Name = "Create" }).ClickAsync();
        await Assertions.Expect(page.Locator("#library-heading")).ToHaveTextAsync("Finance");
        await Assertions.Expect(page.Locator(".toast")).ToContainTextAsync("Folder created.");
        await FolderMenuAsync(page, "New folder inside");
        await page.Locator("#folder-name").FillAsync("Payroll");
        await page.Locator("#folder-name").PressAsync("Enter");
        await Assertions.Expect(page.Locator("#library-heading")).ToHaveTextAsync("Payroll");
        await Assertions.Expect(page.Locator(".breadcrumb")).ToContainTextAsync("Finance");

        await FolderMenuAsync(page, "Rename");
        await page.Locator("#folder-name").FillAsync("Salaries");
        await page.Locator("#folder-name-form").GetByRole(AriaRole.Button, new() { Name = "Rename" }).ClickAsync();
        await Assertions.Expect(page.Locator("#library-heading")).ToHaveTextAsync("Salaries");

        // Drag a guide from the results onto a folder of the tree.
        await page.GotoAsync(server.BaseUrl + "/");
        var card = page.Locator("article.guide-card", new() { HasText = "Quarterly report" });
        await card.DragToAsync(page.Locator("#folder-tree .jstree-anchor", new() { HasText = "Finance" }));
        await Assertions.Expect(page.Locator(".toast").Last).ToContainTextAsync("Moved to Finance.");

        // The keyboard opens a folder from the tree.
        await page.Locator("#folder-tree .jstree-anchor", new() { HasText = "Finance" }).FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator("#library-heading")).ToHaveTextAsync("Finance");
        await Assertions.Expect(page.Locator("#guide-list")).ToContainTextAsync("Quarterly report");
        // The tree opened the folder as a new page: its scripts must have run before the star can be clicked.
        await page.WaitForLoadStateAsync(LoadState.Load);
        await Browser.CaptureAsync(page, "library-folder");

        // The star marks a favourite; the Favourites view lists it.
        var star = page.Locator("article.guide-card", new() { HasText = "Quarterly report" }).Locator("button[data-favourite]");
        await star.ClickAsync();
        await Assertions.Expect(star).ToHaveAttributeAsync("aria-pressed", "true");
        await page.Locator("#favourites-view").ClickAsync();
        await Assertions.Expect(page.Locator("#favourites-view")).ToHaveAttributeAsync("aria-current", "page");
        await Assertions.Expect(page.Locator("#guide-list")).ToContainTextAsync("Quarterly report");

        // Filters change the results in place. The view is a new page: wait for it and its scripts, or the filter
        // would be chosen on the page being left.
        await page.Locator("#all-guides-view").ClickAsync();
        await Assertions.Expect(page.Locator("#all-guides-view")).ToHaveAttributeAsync("aria-current", "page");
        await page.WaitForLoadStateAsync(LoadState.Load);
        await Assertions.Expect(page.Locator("#guide-list")).Not.ToContainTextAsync("Old memo");
        await page.EvaluateAsync("() => { window.nabuSamePage = true; }");
        await page.Locator("#toggle-filters").ClickAsync();
        await page.Locator("#filter-status").SelectOptionAsync("archived");
        await Assertions.Expect(page.Locator("#guide-list")).ToContainTextAsync("Old memo");
        await Assertions.Expect(page).ToHaveURLAsync(StatusArchived());
        (await page.EvaluateAsync<bool>("() => window.nabuSamePage === true")).Should().BeTrue("the results were replaced without loading the page again");

        // Move Salaries to the top level, then delete it and undo. It is inside Finance, which opens to show it.
        await page.Locator("#folder-tree .jstree-anchor", new() { HasText = "Finance" }).ClickAsync();
        await Assertions.Expect(page.Locator("#library-heading")).ToHaveTextAsync("Finance");
        await page.Locator("#folder-tree .jstree-anchor", new() { HasText = "Salaries" }).ClickAsync();
        await Assertions.Expect(page.Locator("#library-heading")).ToHaveTextAsync("Salaries");
        await FolderMenuAsync(page, "Move");
        await page.Locator("#folder-move-target").SelectOptionAsync(new SelectOptionValue { Label = "The top level" });
        await page.Locator("#folder-move-form").GetByRole(AriaRole.Button, new() { Name = "Move" }).ClickAsync();
        await Assertions.Expect(page.Locator(".breadcrumb")).Not.ToContainTextAsync("Finance");

        await FolderMenuAsync(page, "Move to trash");
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm" }).ClickAsync();
        await Assertions.Expect(page.Locator(".toast")).ToContainTextAsync("The folder was moved to the trash.");
        await Assertions.Expect(page.Locator("#folder-tree")).Not.ToContainTextAsync("Salaries");
        await page.Locator(".toast").GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("“Salaries” was restored.");
        await Assertions.Expect(page.Locator("#folder-tree")).ToContainTextAsync("Salaries");

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task Bulk_actions_run_on_the_selected_guides_with_live_progress()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        foreach (var title in new[] { "Bulk one", "Bulk two", "Bulk three" })
        {
            await SeedAsync(server, TestAccount.Owner.Email, title, GuideStatus.Published);
        }

        await page.GotoAsync(server.BaseUrl + "/");
        ILocator Card(string title) => page.Locator("article.guide-card", new() { HasText = title });

        // LIB-09: tag two guides at once; progress shows above the results, which then show the tag.
        await Card("Bulk one").Locator("input.guide-select").CheckAsync();
        await Card("Bulk two").Locator("input.guide-select").CheckAsync();
        await Assertions.Expect(page.Locator("#bulk-count")).ToHaveTextAsync("2 guides selected");
        await page.Locator("#bulk-bar").GetByRole(AriaRole.Button, new() { Name = "Tag" }).ClickAsync();
        await page.Locator("#bulk-tag").FillAsync("Quarter");
        await page.Locator("#bulk-submit").ClickAsync();
        await Assertions.Expect(page.Locator("#bulk-progress-status")).ToHaveTextAsync("2 done, 0 skipped.", new() { Timeout = 30_000 });
        await Assertions.Expect(page.Locator("#bulk-bar")).ToBeHiddenAsync();
        await Assertions.Expect(Card("Bulk one").Locator(".guide-card-tags")).ToContainTextAsync("Quarter");
        await Assertions.Expect(Card("Bulk two").Locator(".guide-card-tags")).ToContainTextAsync("Quarter");
        await Browser.CaptureAsync(page, "library-bulk-tagged");

        // Export them as one zip, offered for download when it is ready.
        await Card("Bulk one").Locator("input.guide-select").CheckAsync();
        await Card("Bulk two").Locator("input.guide-select").CheckAsync();
        await page.Locator("#bulk-bar").GetByRole(AriaRole.Button, new() { Name = "Export" }).ClickAsync();
        await page.Locator("#bulk-format").SelectOptionAsync("Markdown");
        await page.Locator("#bulk-submit").ClickAsync();
        await Assertions.Expect(page.Locator("#bulk-download")).ToBeVisibleAsync(new() { Timeout = 60_000 });
        var download = await page.RunAndWaitForDownloadAsync(() => page.Locator("#bulk-download").ClickAsync());
        download.SuggestedFilename.Should().EndWith(".zip");

        // Move one to the trash; it leaves the results.
        await Card("Bulk three").Locator("input.guide-select").CheckAsync();
        await page.Locator("#bulk-bar").GetByRole(AriaRole.Button, new() { Name = "Move to trash" }).ClickAsync();
        await Assertions.Expect(page.Locator("#bulk-delete-question")).ToContainTextAsync("Move the selected guide to the trash?");
        await page.Locator("#bulk-submit").ClickAsync();
        await Assertions.Expect(page.Locator("#bulk-progress-status")).ToHaveTextAsync("1 done, 0 skipped.", new() { Timeout = 30_000 });
        await Assertions.Expect(Card("Bulk three")).ToHaveCountAsync(0);

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    private static async Task FolderMenuAsync(IPage page, string item)
    {
        await page.Locator("#folder-actions-button").ClickAsync();
        await page.Locator("#folder-actions").GetByRole(AriaRole.Button, new() { Name = item, Exact = true }).ClickAsync();
    }

    private static async Task SeedAsync(NabuServer server, string ownerEmail, string title, GuideStatus status)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NabuDbContext>();
        var owner = await db.Users.Where(u => u.Email == ownerEmail).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        var workspace = await db.WorkspaceMembers.Where(m => m.UserId == owner).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        db.Guides.Add(new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = title, Status = status, CreatedUtc = now, UpdatedUtc = now });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [GeneratedRegex("status=archived")]
    private static partial Regex StatusArchived();
}
