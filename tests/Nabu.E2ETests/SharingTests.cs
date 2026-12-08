using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;
using SkiaSharp;

namespace Nabu.E2ETests;

/// <summary>
/// Acceptance criterion 9 (SHR-01, SHR-02): the owner shares a guide with a colleague who may only read it, and makes
/// a link that anyone can open without signing in, in a separate browser, until the owner revokes it.
/// </summary>
public sealed class SharingTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly TestAccount Grace = new("grace@example.com", "Correct-Horse-Battery-9", "Grace Hopper", "Analytical Engines");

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
    public async Task A_colleague_can_only_read_a_shared_guide_and_a_link_opens_without_signing_in_until_it_is_revoked()
    {
        var server = fixture.Server;
        var owner = await LaunchAsync();
        var page = await owner.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Grace, WorkspaceRole.Editor);
        var guideId = await SeedGuideAsync(server, TestAccount.Owner.Email);

        // SHR-01: the owner shares the guide with Grace, an Editor in the workspace, who may only read it.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await page.Locator("#share-guide").ClickAsync();
        var dialog = page.Locator("#share-dialog");
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await Assertions.Expect(dialog.Locator(".list-group-item", new() { HasText = TestAccount.Owner.DisplayName })).ToContainTextAsync("Owner");
        await dialog.Locator("#share-person").PressSequentiallyAsync("gra");
        await dialog.GetByRole(AriaRole.Option, new() { Name = "Grace Hopper" }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-permission")).ToHaveValueAsync("View");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Share", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync("Shared with Grace Hopper.");
        await Assertions.Expect(dialog.Locator(".share-person", new() { HasText = "Grace Hopper" }).Locator("select")).ToHaveValueAsync("View");

        // SHR-02: a link for anyone, copied to the clipboard.
        await dialog.GetByLabel("Who can open the link").SelectOptionAsync("Anyone");
        await Assertions.Expect(dialog.Locator("#share-link-help")).ToContainTextAsync("without signing in");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Create link" }).ClickAsync();
        var url = dialog.Locator("#share-link-url");
        await Assertions.Expect(url).ToHaveValueAsync(new Regex($"^{Regex.Escape(server.BaseUrl)}/s/[A-Za-z0-9_-]{{43}}$"));
        var link = await url.InputValueAsync();
        await owner.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new() { Origin = server.BaseUrl });
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Copy", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync("Link copied.");
        (await page.EvaluateAsync<string>("navigator.clipboard.readText()")).Should().Be(link);
        await Browser.CaptureAsync(page, "share-dialog");

        // Grace finds the guide shared with her and reads it, but cannot edit or share it.
        var colleague = await LaunchAsync();
        var gracePage = await colleague.Context.NewPageAsync();
        await gracePage.GotoAsync(server.BaseUrl + "/");
        await gracePage.WaitForURLAsync(u => u.Contains("/Account/Login", StringComparison.Ordinal));
        await WebFlows.SignInAsync(gracePage, Grace);
        var card = gracePage.Locator(".guide-card", new() { HasText = "Ordering a laptop" });
        await Assertions.Expect(card).ToContainTextAsync("Shared with you");
        await card.GetByRole(AriaRole.Link, new() { Name = "Ordering a laptop" }).ClickAsync();
        await Assertions.Expect(gracePage.Locator("h1")).ToHaveTextAsync("Ordering a laptop");
        await ExpectImagesLoadedAsync(gracePage);
        await Assertions.Expect(gracePage.Locator("#edit-guide")).ToHaveCountAsync(0);
        await Assertions.Expect(gracePage.Locator("#share-guide")).ToHaveCountAsync(0);
        colleague.ConsoleErrors.Should().BeEmpty();
        var edit = await gracePage.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
        edit!.Status.Should().Be(403, "a View share does not let her edit");

        // A separate browser that has never signed in (a private window) opens the link.
        var stranger = await LaunchAsync();
        var anonymous = await stranger.Context.NewPageAsync();
        var opened = await anonymous.GotoAsync(link);
        opened!.Status.Should().Be(200);
        anonymous.Url.Should().Be(link, "nobody is asked to sign in");
        await Assertions.Expect(anonymous.Locator("h1")).ToHaveTextAsync("Ordering a laptop");
        await ExpectImagesLoadedAsync(anonymous);
        await Assertions.Expect(anonymous.Locator("#edit-guide, #share-guide, #open-in-nabu")).ToHaveCountAsync(0);
        stranger.ConsoleErrors.Should().BeEmpty();
        await Browser.CaptureAsync(anonymous, "share-link-anonymous");

        // SHR-04 and SHR-05 (ADR 0060): the owner gives the link a password and a last day; the stranger must give it.
        await dialog.GetByLabel("Password", new() { Exact = true }).FillAsync("correct horse battery");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Set password" }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync("Password set. Visitors must give it to open the link.");
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Remove the password" })).ToBeVisibleAsync();
        var lastDay = DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await dialog.GetByLabel("Works until").FillAsync(lastDay);
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync("Expiry saved.");
        await Assertions.Expect(dialog.Locator("#share-link-expiry-state")).ToContainTextAsync("The link stops working after");
        await Browser.CaptureAsync(page, "share-dialog-protected");
        await anonymous.ReloadAsync();
        await Assertions.Expect(anonymous.GetByRole(AriaRole.Heading, new() { Name = "This guide is protected" })).ToBeVisibleAsync();
        await Assertions.Expect(anonymous.GetByText("Ordering a laptop")).ToHaveCountAsync(0);
        await anonymous.GetByLabel("Password").FillAsync("wrong guess");
        await anonymous.GetByRole(AriaRole.Button, new() { Name = "Open the guide" }).ClickAsync();
        await Assertions.Expect(anonymous.GetByRole(AriaRole.Alert)).ToHaveTextAsync("That password is not right.");
        await anonymous.GetByLabel("Password").FillAsync("correct horse battery");
        await anonymous.GetByRole(AriaRole.Button, new() { Name = "Open the guide" }).ClickAsync();
        await Assertions.Expect(anonymous.Locator("h1")).ToHaveTextAsync("Ordering a laptop");
        await ExpectImagesLoadedAsync(anonymous);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Remove the password" }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync("Password removed.");

        // The owner revokes the link: it stops working at once.
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Revoke link" }).ClickAsync();
        await dialog.Locator("#share-link-revoke-confirm").ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync("Link revoked. It no longer opens the guide.");
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Create link" })).ToBeVisibleAsync();
        await Assertions.Expect(dialog.Locator("#share-link-access")).ToHaveValueAsync("Anyone");
        var revoked = await anonymous.ReloadAsync();
        revoked!.Status.Should().Be(404);
        await Assertions.Expect(anonymous.Locator("h1")).Not.ToHaveTextAsync("Ordering a laptop");

        // Reopened, the dialog shows the share and no link.
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await page.Locator("#share-guide").ClickAsync();
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await Assertions.Expect(dialog.Locator(".share-person")).ToHaveCountAsync(1);
        await Assertions.Expect(dialog.Locator("#share-link-active")).ToBeHiddenAsync();
        owner.ConsoleErrors.Should().BeEmpty();
    }

    private async Task<Browser> LaunchAsync()
    {
        var browser = await Browser.LaunchAsync(withExtension: false);
        _browsers.Add(browser);
        return browser;
    }

    /// <summary>Every step image on the page has loaded (scrolled into view first: they load lazily).</summary>
    private static async Task ExpectImagesLoadedAsync(IPage page)
    {
        var images = page.Locator("img.step-image");
        await Assertions.Expect(images).ToHaveCountAsync(1);
        await images.First.ScrollIntoViewIfNeededAsync();
        await Assertions.Expect(images.First).ToHaveJSPropertyAsync("complete", true);
        (await images.First.EvaluateAsync<int>("img => img.naturalWidth")).Should().Be(800);
    }

    /// <summary>A guide with a screenshot (with a blurred region) and a text step, owned by the account.</summary>
    private static async Task<Guid> SeedGuideAsync(NabuServer server, string ownerEmail)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, ownerEmail);
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = "Ordering a laptop", SourceDomain = "it.example.com", CreatedUtc = now, UpdatedUtc = now };
        var image = await services.GetRequiredService<IImageProcessor>()
            .ProcessAsync(new MemoryStream(TestData.Screenshot(SKColors.MediumPurple, 800, 500)), new ImageProcessingOptions { Lossless = true }, TestContext.Current.CancellationToken);
        var key = await services.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", TestContext.Current.CancellationToken);
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 0,
            ActionType = StepActionType.Click,
            InstructionHtml = "<p>Click <strong>New request</strong></p>",
            InstructionText = "Click New request",
            ImageBlobKey = key,
            ImageWidth = image.Width,
            ImageHeight = image.Height,
            ViewJson = new StepView { Highlight = new ImageRect(500, 300, 160, 50), Blurs = [new ImageRect(40, 100, 300, 60)] }.ToJson(),
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 1,
            ActionType = StepActionType.Manual,
            InstructionHtml = "<p>Wait for the approval email.</p>",
            InstructionText = "Wait for the approval email.",
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        var db = services.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return guide.Id;
    }
}
