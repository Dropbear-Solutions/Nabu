using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Storage;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.E2ETests;

/// <summary>
/// EDT-10 (ADR 0076) with the real extension: "Capture for step N" in the guide editor asks the extension, which lets the
/// person choose a tab in a window of its own, captures that tab and gives the editor the screenshot, which replaces the
/// step's through the editor's own upload. Without the extension the button says how to get it.
/// </summary>
public sealed class ExtensionStepCaptureTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string WikiOrigin = "https://wiki.e2e.test";
    private const string WikiBackground = "#e6d6fd";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{WikiOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = WikiPage }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Capture_for_a_step_replaces_its_screenshot_with_the_tab_the_person_chose()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);
        var (guideId, stepIds) = await SeedGuideAsync(server, TestAccount.Owner.Email);
        var wiki = await _browser.Context.NewPageAsync();
        await wiki.GotoAsync($"{WikiOrigin}/handbook");
        var editor = await _browser.Context.NewPageAsync();
        await editor.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");

        // The extension's bridge is in the editor (a page of a server the extension knows) and says it is signed in.
        (await editor.EvaluateAsync<bool?>(
            """
            () => new Promise((resolve) => {
              const timer = setTimeout(() => resolve(null), 10000);
              window.addEventListener('message', (event) => {
                if (event.source === window && event.data && event.data.source === 'nabu-extension' && event.data.type === 'ready') {
                  clearTimeout(timer);
                  resolve(event.data.signedIn === true);
                }
              });
              window.postMessage({ source: 'nabu-page', type: 'hello' }, location.origin);
            })
            """)).Should().BeTrue();

        // A page can ask only while a person is acting on it: a message a script posts long after the last click (here
        // after Chrome's five seconds of user activation have run out) is refused, and no window opens.
        (await editor.EvaluateAsync<string?>(
            """
            () => new Promise((resolve) => {
              setTimeout(() => resolve(null), 10000);
              window.addEventListener('message', (event) => {
                if (event.data && event.data.source === 'nabu-extension' && event.data.requestId === 'scripted') {
                  resolve(event.data.type + ':' + event.data.reason);
                }
              });
              setTimeout(() => window.postMessage({ source: 'nabu-page', type: 'capture', requestId: 'scripted', workspaceId: '00000000-0000-0000-0000-000000000000', step: 1 }, location.origin), 6000);
            })
            """)).Should().Be("capture-failed:refused");
        _browser.Context.Pages.Should().NotContain(p => p.Url.Contains("/capture/capture.html", StringComparison.Ordinal));

        // Step 2's menu: "Capture for step 2". The extension's window lists the person's tabs but not the editor's.
        var card = editor.Locator($".step-card[data-step-id='{stepIds[1]}']");
        await card.GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
        var chooserOpened = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.Contains("/capture/capture.html", StringComparison.Ordinal), Timeout = 15_000 });
        await card.GetByRole(AriaRole.Button, new() { Name = "Capture for step 2" }).ClickAsync();
        var chooser = await chooserOpened;
        await Assertions.Expect(chooser.GetByRole(AriaRole.Heading, new() { Name = "Capture for step 2" })).ToBeVisibleAsync();
        await Assertions.Expect(chooser.GetByRole(AriaRole.Radio, new() { Name = "Team handbook" })).ToBeVisibleAsync();
        await Assertions.Expect(chooser.GetByRole(AriaRole.Radio, new() { Name = "Edit Handbook" })).ToHaveCountAsync(0);

        // The wiki tab is captured and the step has its screenshot.
        await chooser.GetByRole(AriaRole.Radio, new() { Name = "Team handbook" }).CheckAsync();
        await chooser.GetByRole(AriaRole.Button, new() { Name = "Capture this tab" }).ClickAsync();
        await Assertions.Expect(card.Locator(".step-figure")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Assertions.Expect(card.Locator("img.step-original")).ToHaveJSPropertyAsync("complete", true);

        var keys = await ImageKeysAsync(server, guideId);
        keys[stepIds[0]].Should().BeNull("only the chosen step changes");
        keys[stepIds[1]].Should().NotBeNull();
        var corner = CornerColour(await ReadAsync(server, keys[stepIds[1]]!));
        Near(corner, WikiBackground).Should().BeTrue($"the screenshot is of the wiki tab, not #{corner.Red:x2}{corner.Green:x2}{corner.Blue:x2}");

        // The window closed itself once the editor had the screenshot.
        await WaitUntilAsync(() => chooser.IsClosed);
        _browser.ConsoleErrors.Where(e => e.StartsWith("chrome-extension://", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public async Task Without_the_extension_the_button_says_how_to_get_it()
    {
        var server = fixture.Server;
        await using var plain = await Browser.LaunchAsync(withExtension: false);
        var page = await plain.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var (guideId, stepIds) = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");

        var card = page.Locator($".step-card[data-step-id='{stepIds[0]}']");
        await card.GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
        await card.GetByRole(AriaRole.Button, new() { Name = "Capture for step 1" }).ClickAsync();

        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Capture a tab with the browser extension" });
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        await Assertions.Expect(dialog.Locator("#extension-missing")).ToBeVisibleAsync();
        await Assertions.Expect(dialog.Locator("#extension-missing")).ToContainTextAsync("Install the Nabu browser extension");
        await Assertions.Expect(dialog.Locator("#extension-missing")).ToContainTextAsync(server.BaseUrl);
        await Assertions.Expect(dialog.Locator("#extension-signed-out")).ToBeHiddenAsync();
        await Assertions.Expect(dialog).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        (await ImageKeysAsync(server, guideId)).Values.Should().OnlyContain(k => k == null);
    }

    /// <summary>A guide owned by the account with two steps without screenshots.</summary>
    private static async Task<(Guid Id, Guid[] Steps)> SeedGuideAsync(NabuServer server, string ownerEmail)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NabuDbContext>();
        var (owner, workspace) = await TestData.MemberAsync(server, ownerEmail);
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = "Handbook", CreatedUtc = now, UpdatedUtc = now };
        Step TextStep(int order, string text) => new()
        {
            GuideId = guide.Id,
            SortOrder = order,
            ActionType = StepActionType.Manual,
            InstructionHtml = $"<p>{text}</p>",
            InstructionText = text,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        guide.Steps.Add(TextStep(0, "Open the handbook."));
        guide.Steps.Add(TextStep(1, "Find the travel policy."));
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (guide.Id, [.. guide.Steps.Select(s => s.Id)]);
    }

    private static async Task<Dictionary<Guid, string?>> ImageKeysAsync(NabuServer server, Guid guideId)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        return await db.Steps.AsNoTracking().Where(s => s.GuideId == guideId).ToDictionaryAsync(s => s.Id, s => s.ImageBlobKey, TestContext.Current.CancellationToken);
    }

    private static async Task<byte[]> ReadAsync(NabuServer server, string key)
    {
        var blobs = server.Services.GetRequiredService<IBlobStore>();
        await using var stream = await blobs.OpenReadAsync(key, TestContext.Current.CancellationToken);
        stream.Should().NotBeNull(key);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, TestContext.Current.CancellationToken);
        return copy.ToArray();
    }

    private static SkiaSharp.SKColor CornerColour(byte[] image)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(image);
        return bitmap.GetPixel(1, 1);
    }

    /// <summary>A colour within a few steps of <paramref name="expected"/> (#rrggbb) in each channel: images may be stored lossy.</summary>
    private static bool Near(SkiaSharp.SKColor actual, string expected)
    {
        var colour = SkiaSharp.SKColor.Parse(expected);
        return Math.Abs(actual.Red - colour.Red) <= 6 && Math.Abs(actual.Green - colour.Green) <= 6 && Math.Abs(actual.Blue - colour.Blue) <= 6;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        condition().Should().BeTrue();
    }

    /// <summary>A page of another site, open in a tab of its own, whose screenshot the person wants for a step.</summary>
    private const string WikiPage =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Team handbook</title><style>html { background: #e6d6fd; }</style></head>
        <body>
          <main>
            <h1>Team handbook</h1>
            <p>Travel is booked through the travel desk.</p>
          </main>
        </body>
        </html>
        """;
}
