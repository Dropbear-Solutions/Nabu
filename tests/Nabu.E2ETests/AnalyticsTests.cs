using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Analytics;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.E2ETests;

/// <summary>
/// ANL-01, ANL-03 and ANL-06 (ADR 0063) in a real browser: the views of a guide and of the workspace, drawn by Chart.js
/// under the site's Content Security Policy with nothing refused, the same figures in the table under the chart, the
/// periods, the "most viewed" order and the privacy setting.
/// </summary>
public sealed class AnalyticsTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private const string Title = "Booking a desk";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Owners_see_how_often_their_guides_are_read()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guideId = await SeedReadGuideAsync(server);

        // The guide: three readers today, in the figures, the chart and its table.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await page.GetByRole(AriaRole.Link, new() { Name = "Views" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = $"Views of {Title}" })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#views-period")).ToHaveTextAsync("3");
        await Assertions.Expect(page.Locator("#visitors-period")).ToHaveTextAsync("3");
        var chart = page.GetByRole(AriaRole.Img, new() { NameRegex = new System.Text.RegularExpressions.Regex("^Views per day from .+: 3 in all") });
        await Assertions.Expect(chart).ToBeVisibleAsync();
        // The canvas and its label come with the page; Chart.js draws on it once its script has run.
        await page.WaitForFunctionAsync("() => window.Chart && window.Chart.getChart(document.getElementById('views-chart'))");
        (await page.EvaluateAsync<int>("() => window.Chart.getChart(document.getElementById('views-chart')).data.datasets[0].data.reduce((a, b) => a + b, 0)"))
            .Should().Be(3, "the chart draws the page's figures");
        var box = await chart.BoundingBoxAsync();
        (box!.Width, box.Height).Should().Match<(float Width, float Height)>(b => b.Width > 300 && b.Height > 200);

        // The same figures without the chart, reached from the keyboard.
        await page.Locator("#views-table summary").FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator("#views-table tbody tr").First).ToContainTextAsync("3");
        await Browser.CaptureAsync(page, "guide-analytics");

        // Another period.
        await page.GetByRole(AriaRole.Link, new() { Name = "Last 7 days" }).ClickAsync();
        await Assertions.Expect(page.Locator("#views-table tbody tr")).ToHaveCountAsync(7);
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Last 7 days" })).ToHaveAttributeAsync("aria-current", "page");

        // The workspace: the guide among the most read, and the library's "most viewed" order.
        await page.GotoAsync($"{server.BaseUrl}/");
        var library = page.Url.Split('?')[0].TrimEnd('/');
        await page.GetByRole(AriaRole.Button, new() { Name = "Administration" }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Analytics" }).ClickAsync();
        await Assertions.Expect(page.Locator("#most-viewed")).ToContainTextAsync(Title);
        await Assertions.Expect(page.Locator("#views-chart")).ToBeVisibleAsync();
        await Browser.CaptureAsync(page, "workspace-analytics");
        await page.GotoAsync($"{library}?sort=mostviewed");
        await Assertions.Expect(page.Locator("#library-sort")).ToHaveValueAsync("mostviewed");

        // ANL-06: the privacy setting, chosen by its label.
        await page.GotoAsync($"{library}/settings#analytics");
        await Assertions.Expect(page.GetByLabel("Count views, without names (recommended)")).ToBeCheckedAsync();
        await page.GetByLabel("Record nothing").CheckAsync();
        await page.Locator("#analytics-form").GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Settings saved.");
        await Assertions.Expect(page.GetByLabel("Record nothing")).ToBeCheckedAsync();
        await page.GetByLabel("Count views, without names (recommended)").CheckAsync();
        await page.Locator("#analytics-form").GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(page.GetByLabel("Count views, without names (recommended)")).ToBeCheckedAsync();

        _browser.ConsoleErrors.Should().BeEmpty("Chart.js runs under the Content Security Policy");
    }

    /// <summary>A guide of the owner's, read today by three people from three browsers.</summary>
    private static async Task<Guid> SeedReadGuideAsync(NabuServer server)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = Title, CreatedUtc = now, UpdatedUtc = now };
        guide.Steps.Add(new Step { GuideId = guide.Id, SortOrder = 0, ActionType = StepActionType.Manual, InstructionHtml = "<p>Pick a desk.</p>", InstructionText = "Pick a desk.", CreatedUtc = now, UpdatedUtc = now });
        var db = services.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var recorder = services.GetRequiredService<ViewRecorder>();
        foreach (var browser in new[] { "Firefox/140.0", "Chrome/140.0", "Safari/605.1.15" })
        {
            var counted = await recorder.RecordAsync(new ViewRequest(ItemRef.Guide(guide.Id), workspace, owner, null, ViewSource.ShareLink, "203.0.113.7", "Mozilla/5.0 " + browser), TestContext.Current.CancellationToken);
            counted.Should().BeTrue();
        }

        // ADR 0080: the readings are counted once the outbox delivers them, which the server's job worker does at once.
        for (var wait = Stopwatch.StartNew(); ; await Task.Delay(100, TestContext.Current.CancellationToken))
        {
            var counted = await db.GuideViewTotals.AsNoTracking().Where(t => t.GuideId == guide.Id).Select(t => (long?)t.Views).SingleOrDefaultAsync(TestContext.Current.CancellationToken);
            if (counted == 3)
            {
                break;
            }

            wait.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15), "the outbox delivers readings within seconds");
        }

        return guide.Id;
    }
}
