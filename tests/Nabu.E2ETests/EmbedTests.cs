using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;

namespace Nabu.E2ETests;

/// <summary>
/// SHR-06 and SHR-07 (ADR 0060) in real browsers: the owner lists the intranet among the sites that may show guides
/// and copies a guide's embed code from its share dialog. A page of the intranet shows the guide in a frame, one step at
/// a time, with the buttons and the arrow keys; a site that is not listed gets nothing (the browser refuses the frame).
/// The two sites are small servers on this computer, on their own ports: other origins, and (unlike a page Playwright
/// answers itself) on the same network as Nabu, so the browser's private network rules leave the frame alone.
/// </summary>
public sealed class EmbedTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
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
    public async Task A_listed_site_shows_a_guide_step_by_step_and_any_other_site_gets_nothing()
    {
        var server = fixture.Server;
        using var intranetSite = new StaticSite();
        using var elsewhereSite = new StaticSite();
        var owner = await LaunchAsync();
        var page = await owner.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guideId = await SeedAsync(server);

        // The owner lists the intranet among the sites that may show the workspace's guides.
        await page.GotoAsync($"{server.BaseUrl}/");
        await page.GotoAsync(page.Url.Split('?')[0].TrimEnd('/') + "/settings");
        await page.GetByLabel("Sites that may show guides").FillAsync(intranetSite.Origin);
        await page.Locator("#embedding-form").GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Settings saved.");

        // The share dialog gives the code for a link anyone can open.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await page.Locator("#share-guide").ClickAsync();
        var dialog = page.Locator("#share-dialog");
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await dialog.GetByLabel("Who can open the link").SelectOptionAsync("Anyone");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Create link" }).ClickAsync();
        var code = dialog.GetByLabel("Code to show the guide in another site");
        await Assertions.Expect(code).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^<iframe src=\"https://localhost:\\d+/embed/[A-Za-z0-9_-]{43}\" title=\"Desk booking\""));
        await Assertions.Expect(dialog.Locator("#share-link-embed-help")).ToHaveTextAsync("Only the sites listed below or by your workspace can show it.");
        var snippet = await code.InputValueAsync();
        intranetSite.Html = elsewhereSite.Html = Page(snippet);
        await Browser.CaptureAsync(page, "share-dialog-embed");
        owner.ConsoleErrors.Should().BeEmpty();

        // A page of the intranet shows the guide, and its reader goes through it one step at a time.
        var reader = await LaunchAsync();
        var intranet = await reader.Context.NewPageAsync();
        await intranet.GotoAsync(intranetSite.Origin + "/");
        var frame = intranet.FrameLocator("iframe");
        await Assertions.Expect(frame.Locator("h1")).ToHaveTextAsync("Desk booking");
        await frame.GetByRole(AriaRole.Link, new() { Name = "Step by step" }).ClickAsync();
        var position = frame.Locator(".guide-slideshow-position");
        await Assertions.Expect(position).ToHaveTextAsync("1 of 3");
        await Assertions.Expect(frame.Locator(".guide-step:visible")).ToHaveCountAsync(1);
        await Assertions.Expect(frame.Locator(".guide-step:visible")).ToContainTextAsync("Open the booking page.");
        await Assertions.Expect(frame.GetByRole(AriaRole.Button, new() { Name = "Previous" })).ToBeDisabledAsync();
        await frame.GetByRole(AriaRole.Button, new() { Name = "Next" }).ClickAsync();
        await Assertions.Expect(position).ToHaveTextAsync("2 of 3");
        await Assertions.Expect(frame.Locator(".guide-step:visible")).ToContainTextAsync("Choose a free desk.");
        await intranet.Keyboard.PressAsync("ArrowRight");
        await Assertions.Expect(position).ToHaveTextAsync("3 of 3");
        await Assertions.Expect(frame.GetByRole(AriaRole.Button, new() { Name = "Next" })).ToBeDisabledAsync();
        await Assertions.Expect(frame.GetByRole(AriaRole.Button, new() { Name = "Previous" })).ToBeFocusedAsync();
        await intranet.Keyboard.PressAsync("ArrowLeft");
        await Assertions.Expect(position).ToHaveTextAsync("2 of 3");
        await Browser.CaptureAsync(intranet, "embed-step-by-step");

        // Text only, inside the frame too.
        await frame.GetByRole(AriaRole.Link, new() { Name = "Text only" }).ClickAsync();
        await Assertions.Expect(frame.Locator(".guide-step")).ToHaveCountAsync(3);
        await Assertions.Expect(frame.Locator(".guide-slideshow")).ToHaveCountAsync(0);
        reader.ConsoleErrors.Should().BeEmpty();

        // Any other site: the browser refuses to show Nabu in its frame.
        var outsider = await LaunchAsync();
        var elsewhere = await outsider.Context.NewPageAsync();
        await elsewhere.GotoAsync(elsewhereSite.Origin + "/");
        await Assertions.Expect(elsewhere.Locator("h1")).ToHaveTextAsync("Intranet");
        await elsewhere.WaitForTimeoutAsync(1000);
        (await elsewhere.FrameLocator("iframe").Locator("h1:has-text('Desk booking')").CountAsync()).Should().Be(0);
        outsider.ConsoleErrors.Should().Contain(e => e.Contains("frame-ancestors", StringComparison.Ordinal), "the browser says why it refused the frame");
    }

    private static string Page(string snippet) => "<!DOCTYPE html><html lang=\"en\"><head><title>Intranet</title></head><body><h1>Intranet</h1>" + snippet + "</body></html>";

    private async Task<Browser> LaunchAsync()
    {
        var browser = await Browser.LaunchAsync(withExtension: false);
        _browsers.Add(browser);
        return browser;
    }

    /// <summary>A guide of the owner's with three steps, in a shared folder.</summary>
    private static async Task<Guid> SeedAsync(NabuServer server)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
        await using var scope = server.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<FolderCommands>()
            .CreateAsync(workspace, owner, Nabu.Core.Workspaces.WorkspaceRole.Owner, parentId: null, "Office handbook", TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = created.FolderId!.Value, Title = "Desk booking", CreatedUtc = now, UpdatedUtc = now };
        foreach (var (text, order) in new[] { ("Open the booking page.", 0), ("Choose a free desk.", 1), ("Confirm the booking.", 2) })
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
        return guide.Id;
    }

    /// <summary>A site on this computer that answers every request with <see cref="Html"/>.</summary>
    private sealed class StaticSite : IDisposable
    {
        private readonly HttpListener _listener = new();

        public StaticSite()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Origin = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Origin + "/");
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public string Origin { get; }

        public string Html { get; set; } = "<!DOCTYPE html><title>Empty</title>";

        public void Dispose() => _listener.Close();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                var body = Encoding.UTF8.GetBytes(Html);
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }
    }
}
