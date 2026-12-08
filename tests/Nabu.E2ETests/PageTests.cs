using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;
using SkiaSharp;

namespace Nabu.E2ETests;

/// <summary>
/// PAG-01 to PAG-05 (ADR 0059) in real browsers: the owner makes a page from the SOP template in a shared folder, types
/// its headings and text in place, adds a guide, a YouTube video and an image, moves blocks with the buttons and from
/// the keyboard and removes one; a reload shows every change was saved. A reader then reads it: the table of contents
/// leads to its headings and its guide, and nothing loads from YouTube until the reader asks for the video.
/// </summary>
public sealed class PageTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly TestAccount Vic = new("vic@example.com", "Correct-Horse-Battery-9", "Vic Viewer", "Analytical Engines");

    private Browser _owner = null!;
    private Browser _reader = null!;

    public async ValueTask InitializeAsync()
    {
        _owner = await Browser.LaunchAsync(withExtension: false);
        _reader = await Browser.LaunchAsync(withExtension: false);
    }

    public async ValueTask DisposeAsync()
    {
        await _owner.DisposeAsync();
        await _reader.DisposeAsync();
    }

    [Fact]
    public async Task A_page_made_from_a_template_is_edited_block_by_block_and_read_with_its_table_of_contents()
    {
        var server = fixture.Server;
        var page = await _owner.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Vic, WorkspaceRole.Viewer);
        var folderId = await SeedAsync(server);

        // PAG-05: "New page" in the folder, from the SOP template.
        await page.GotoAsync($"{server.BaseUrl}/?folder={folderId}");
        await page.GetByRole(AriaRole.Button, new() { Name = "New page" }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "New page" });
        await dialog.GetByLabel("Title").FillAsync("Desk booking procedure");
        await dialog.GetByLabel("Standard operating procedure").CheckAsync();
        await Browser.CaptureAsync(page, "page-new-dialog");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Create page" }).ClickAsync();
        await page.WaitForURLAsync(new Regex("/pages/[0-9a-f-]{36}/edit$"));
        var pageUrl = page.Url[..^"/edit".Length];
        var blocks = page.Locator("#block-list > .page-block");
        await Assertions.Expect(blocks).ToHaveCountAsync(10);
        await Assertions.Expect(page.GetByLabel("Title", new() { Exact = true })).ToHaveValueAsync("Desk booking procedure");

        // PAG-01: headings and rich text, typed in place.
        var purpose = blocks.Nth(0).GetByLabel("Heading text");
        await Assertions.Expect(purpose).ToHaveValueAsync("Purpose");
        await purpose.FillAsync("Why we book desks");
        await blocks.Nth(1).Locator(".ql-editor").ClickAsync();
        await page.Keyboard.PressAsync("ControlOrMeta+A");
        await page.Keyboard.TypeAsync("So that everyone finds a desk on busy days.");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // PAG-01 and PAG-03: a guide of the workspace, found by its title.
        await AddAsync(page, "Guide");
        var picker = page.GetByRole(AriaRole.Dialog, new() { Name = "Choose a guide" });
        await picker.GetByLabel("Find a guide").FillAsync("desk");
        await picker.GetByLabel("Desk booking").CheckAsync();
        await picker.GetByRole(AriaRole.Button, new() { Name = "Choose", Exact = true }).ClickAsync();
        await Assertions.Expect(blocks).ToHaveCountAsync(11);
        var guide = await LastBlockAsync(page);
        await Assertions.Expect(guide.Locator(".block-guide-title")).ToHaveTextAsync("Desk booking");

        // PAG-02: a YouTube video by its address, with a caption.
        await AddAsync(page, "Video");
        await Assertions.Expect(blocks).ToHaveCountAsync(12);
        var video = await LastBlockAsync(page);
        await Assertions.Expect(video.GetByLabel("Video address")).ToBeFocusedAsync();
        await page.Keyboard.TypeAsync("https://youtu.be/dQw4w9WgXcQ");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(video.Locator(".block-preview")).ToContainTextAsync("YouTube video: https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        await video.GetByLabel("Caption").FillAsync("How to book a desk, in two minutes");

        // PAG-02: an image, with its alternative text.
        await AddAsync(page, "Image");
        await Assertions.Expect(blocks).ToHaveCountAsync(13);
        var image = await LastBlockAsync(page);
        await image.Locator("input.block-file").SetInputFilesAsync(new FilePayload { Name = "floor.png", MimeType = "image/png", Buffer = TestData.Screenshot(SKColors.SteelBlue, 640, 360) });
        await Assertions.Expect(image.Locator("img.block-image")).ToHaveJSPropertyAsync("naturalWidth", 640);
        await image.GetByLabel("Alternative text").FillAsync("The floor plan, with free desks in green");

        // The image moves up with its button, then again from the keyboard; the focus stays on the block.
        var moveUp = image.GetByRole(AriaRole.Button, new() { Name = "Move up" });
        await moveUp.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(moveUp).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Alt+ArrowUp");
        (await KindsAsync(page)).TakeLast(3).Should().Equal("Image", "Guide", "Video");

        // The text under "Records and review" is removed, after a question.
        await blocks.Nth(9).GetByRole(AriaRole.Button, new() { Name = "Delete block" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm" }).ClickAsync();
        await Assertions.Expect(blocks).ToHaveCountAsync(12);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(page.Locator(".modal-backdrop")).ToHaveCountAsync(0);
        await Browser.CaptureAsync(page, "page-editor");

        // A reload shows every change was saved.
        await page.ReloadAsync();
        (await KindsAsync(page)).Should().Equal("Heading", "Text", "Heading", "Text", "Heading", "Text", "Heading", "Text", "Heading", "Image", "Guide", "Video");
        await Assertions.Expect(blocks.Nth(0).GetByLabel("Heading text")).ToHaveValueAsync("Why we book desks");
        (await blocks.Nth(1).Locator(".ql-editor").InnerHTMLAsync()).Should().Be("<p>So that everyone finds a desk on busy days.</p>");
        await Assertions.Expect(blocks.Nth(9).GetByLabel("Alternative text")).ToHaveValueAsync("The floor plan, with free desks in green");
        await Assertions.Expect(blocks.Nth(11).GetByLabel("Caption")).ToHaveValueAsync("How to book a desk, in two minutes");

        // A reader reads it: the table of contents leads to the guide, and the video loads only when asked for.
        var reader = await _reader.Context.NewPageAsync();
        await reader.GotoAsync(server.BaseUrl + "/Account/Login");
        await WebFlows.SignInAsync(reader, Vic);
        var fromYouTube = new List<string>();
        reader.Request += (_, request) =>
        {
            if (request.Url.Contains("youtube", StringComparison.Ordinal))
            {
                fromYouTube.Add(request.Url);
            }
        };
        await reader.RouteAsync("https://www.youtube-nocookie.com/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = "<!DOCTYPE html><title>Player</title><p>Player</p>" }));
        await reader.GotoAsync(pageUrl);
        var contents = reader.GetByRole(AriaRole.Navigation, new() { Name = "Contents" });
        await Assertions.Expect(contents.GetByRole(AriaRole.Link)).ToHaveTextAsync(["Why we book desks", "Scope", "Roles and responsibilities", "Procedure", "Records and review", "Desk booking"]);
        await contents.GetByRole(AriaRole.Link, new() { Name = "Desk booking" }).ClickAsync();
        await Assertions.Expect(reader.GetByRole(AriaRole.Heading, new() { Name = "Desk booking", Exact = true })).ToBeInViewportAsync();
        await Assertions.Expect(reader.Locator(".page-guide .guide-step").First).ToContainTextAsync("Open the booking page.");
        await Assertions.Expect(reader.Locator(".page-image img")).ToHaveAttributeAsync("alt", "The floor plan, with free desks in green");
        await Assertions.Expect(reader.Locator("#edit-page")).ToHaveCountAsync(0);
        fromYouTube.Should().BeEmpty("nothing loads from YouTube until the reader asks for the video");

        await reader.GetByRole(AriaRole.Button, new() { Name = "Play the video from YouTube" }).ClickAsync();
        await Assertions.Expect(reader.FrameLocator(".page-video iframe").Locator("p")).ToHaveTextAsync("Player");
        await Assertions.Expect(reader.Locator(".page-video iframe")).ToHaveAttributeAsync("src", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?autoplay=1");
        fromYouTube.Should().OnlyContain(url => url.StartsWith("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", StringComparison.Ordinal));
        await Browser.CaptureAsync(reader, "page-viewer");

        _owner.ConsoleErrors.Should().BeEmpty();
        _reader.ConsoleErrors.Should().BeEmpty();
    }

    private static ILocator Status(IPage page) => page.Locator("#save-status");

    private static Task AddAsync(IPage page, string kind) =>
        page.Locator("#add-blocks").GetByRole(AriaRole.Button, new() { Name = kind, Exact = true }).ClickAsync();

    /// <summary>The last block, by its ID (so the locator keeps pointing at it when blocks move).</summary>
    private static async Task<ILocator> LastBlockAsync(IPage page)
    {
        var id = await page.Locator("#block-list > .page-block").Last.GetAttributeAsync("data-block-id");
        return page.Locator($"#block-list > .page-block[data-block-id='{id}']");
    }

    private static Task<string[]> KindsAsync(IPage page) =>
        page.Locator("#block-list > .page-block").EvaluateAllAsync<string[]>("cards => cards.map(c => c.dataset.kind)");

    /// <summary>A shared folder with a guide of the owner's in it, which Vic reads by default.</summary>
    private static async Task<Guid> SeedAsync(NabuServer server)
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
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return created.FolderId.Value;
    }
}
