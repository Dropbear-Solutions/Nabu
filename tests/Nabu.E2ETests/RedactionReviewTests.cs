using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Privacy;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;
using SkiaSharp;

namespace Nabu.E2ETests;

/// <summary>
/// PRV-03 and PRV-07 (ADR 0043) in a real browser: Ed, an editor (not an admin), opens his guide. Its screenshot shows
/// with what the detectors found already blurred, a banner says two areas wait for review, and the image editor lists
/// them. He keeps the email address and removes the phone number, which was not one, then finishes the review: what is
/// left blurred becomes part of the screenshot, and the workspace keeps the original for its Owners and Admins.
/// </summary>
public sealed class RedactionReviewTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private const int ImageWidth = 1000;
    private const int ImageHeight = 600;
    private static readonly TestAccount Ed = new("ed.redaction@example.com", "Correct-Horse-Battery-9", "Ed Editor", "Analytical Engines");

    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task An_editor_keeps_one_area_removes_another_and_finishes_the_review()
    {
        var server = fixture.Server;
        var owner = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(owner, server, TestAccount.Owner);
        await TestData.AddMemberAsync(server, TestAccount.Owner.Email, Ed, WorkspaceRole.Editor);
        var (guideId, stepId, imageKey) = await SeedGuideAsync(server);
        await owner.CloseAsync();

        // Ed signs in in the same browser, once the owner's session is gone.
        await _browser.Context.ClearCookiesAsync();
        var page = await _browser.Context.NewPageAsync();
        await page.GotoAsync(server.BaseUrl + "/Account/Login");
        await WebFlows.SignInAsync(page, Ed);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");

        // An editor gets the screenshot with everything blurred drawn in (never the stored one, which only admins open).
        var card = page.Locator($".step-card[data-step-id='{stepId}']");
        await Assertions.Expect(card.Locator("img.step-original")).ToHaveJSPropertyAsync("naturalWidth", ImageWidth);
        (await card.Locator("img.step-original").GetAttributeAsync("src")).Should().Contain("/editable");
        await Assertions.Expect(card.Locator(".step-redactions-pending")).ToHaveTextAsync("2 areas to review");
        var banner = page.Locator("#redaction-review");
        await Assertions.Expect(banner).ToBeVisibleAsync();
        await Assertions.Expect(banner).ToContainTextAsync("Nabu blurred 2 areas that look like personal data.");

        // The image editor lists them; Ed keeps the email address and removes the phone number.
        await card.GetByRole(AriaRole.Button, new() { Name = "Edit image" }).Last.ClickAsync();
        var modal = page.Locator("#image-editor");
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        var list = modal.Locator("#ie-redaction-list > li");
        await Assertions.Expect(list).ToHaveCountAsync(2);
        await Assertions.Expect(list.Nth(0)).ToContainTextAsync("Email address");
        await Assertions.Expect(list.Nth(1)).ToContainTextAsync("Phone number");
        await Assertions.Expect(modal.Locator("#ie-pending-count")).ToHaveTextAsync("2 to review");
        await modal.GetByRole(AriaRole.Button, new() { Name = "Keep area 1 blurred" }).ClickAsync();
        await modal.GetByRole(AriaRole.Button, new() { Name = "Remove area 2: it is not personal data" }).ClickAsync();
        await Assertions.Expect(list).ToHaveCountAsync(1);
        await Assertions.Expect(list.Nth(0)).ToContainTextAsync("Kept");
        await Assertions.Expect(modal.Locator("#ie-pending-count")).ToBeHiddenAsync();
        await Browser.CaptureAsync(page, "redaction-review");
        await modal.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync();
        await Assertions.Expect(modal).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator("#save-status")).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(card.Locator(".step-redactions-pending")).ToBeHiddenAsync();
        await Assertions.Expect(banner).Not.ToContainTextAsync("Nabu blurred");

        var view = StepView.Parse((await StepAsync(server, stepId)).ViewJson);
        view.Redactions.Should().ContainSingle().Which.Should().Match<Redaction>(r => r.Kind == RedactionKind.Email && r.Kept);

        // Finish review: the kept area becomes part of the screenshot, and the banner goes.
        await page.GetByRole(AriaRole.Button, new() { Name = "Finish review" }).ClickAsync();
        await page.Locator(".modal.show").GetByRole(AriaRole.Button, new() { Name = "Confirm" }).ClickAsync();
        await Assertions.Expect(banner).ToBeHiddenAsync(new() { Timeout = 60_000 });
        var layers = JsonDocument.Parse((await card.Locator(".step-frame").GetAttributeAsync("data-layers"))!).RootElement;
        layers.GetProperty("redactions").GetInt32().Should().Be(0);
        layers.GetProperty("blurs").GetInt32().Should().Be(0);

        var step = await StepAsync(server, stepId);
        step.ImageFlattenedUtc.Should().NotBeNull();
        step.OriginalBlobKey.Should().Be(imageKey, "the workspace keeps originals for its Owners and Admins by default");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    private static async Task<Step> StepAsync(NabuServer server, Guid stepId)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Steps.AsNoTracking().SingleAsync(s => s.Id == stepId, TestContext.Current.CancellationToken);
    }

    /// <summary>Ed's guide with one screenshot in which the detectors found an email address and a phone number.</summary>
    private static async Task<(Guid GuideId, Guid StepId, string ImageKey)> SeedGuideAsync(NabuServer server)
    {
        var (ed, workspace) = await TestData.MemberAsync(server, Ed.Email);
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, ed, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = ed, FolderId = folder, Title = "Updating a customer", CreatedUtc = now, UpdatedUtc = now };
        var image = await services.GetRequiredService<IImageProcessor>()
            .ProcessAsync(new MemoryStream(TestData.Screenshot(SKColors.LightSteelBlue, ImageWidth, ImageHeight)), new ImageProcessingOptions { Lossless = true }, TestContext.Current.CancellationToken);
        var key = await services.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", TestContext.Current.CancellationToken);
        var view = new StepView
        {
            Highlight = new ImageRect(600, 400, 160, 60),
            Redactions =
            [
                new Redaction(Guid.NewGuid(), new ImageRect(100, 120, 260, 30), RedactionKind.Email),
                new Redaction(Guid.NewGuid(), new ImageRect(100, 200, 200, 30), RedactionKind.Phone),
            ],
        };
        var step = new Step
        {
            GuideId = guide.Id,
            SortOrder = 0,
            ActionType = StepActionType.Click,
            InstructionHtml = "<p>Open the customer record.</p>",
            InstructionText = "Open the customer record.",
            ImageBlobKey = key,
            ImageWidth = image.Width,
            ImageHeight = image.Height,
            ViewJson = view.ToJson(),
            FlattenDueUtc = now.AddDays(7),
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        guide.Steps.Add(step);
        var db = services.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (guide.Id, step.Id, key);
    }
}
