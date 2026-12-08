using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.E2ETests;

/// <summary>
/// GUI-01 and GUI-02 (ADR 0049) with the real extension: the side panel lists the workspace's guides for the site in the
/// tab in front (published first), follows the person to another tab, searches the library and opens a guide in a new
/// tab from the keyboard. Playwright cannot reach Chrome's side panel itself, so the panel's page is opened in a tab of
/// the same window, where it follows the tab in front exactly as it does in the side panel.
/// </summary>
public sealed class ExtensionSidePanelTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string OrdersOrigin = "https://orders.e2e.test";
    private const string FinanceOrigin = "https://finance.e2e.test";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        foreach (var (origin, title) in new[] { (OrdersOrigin, "Orders"), (FinanceOrigin, "Finance") })
        {
            await _browser.Context.RouteAsync($"{origin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = $"<!doctype html><html lang=\"en\"><head><title>{title}</title></head><body><h1>{title}</h1></body></html>" }));
        }
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Lists_the_guides_for_the_site_in_front_and_searches_the_library()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);
        var draft = await SeedAsync(server, "Refund an order", "orders.e2e.test", GuideStatus.Draft);
        var published = await SeedAsync(server, "Ship an order", "orders.e2e.test", GuideStatus.Published);
        var books = await SeedAsync(server, "Close the books for the month", "finance.e2e.test", GuideStatus.Published);

        var panel = await _browser.Context.NewPageAsync();
        await panel.GotoAsync(_browser.ExtensionUrl("sidepanel/sidepanel.html"));
        await Assertions.Expect(panel.GetByRole(AriaRole.Heading, new() { Name = "Nabu guides" })).ToBeVisibleAsync();
        var orders = await _browser.Context.NewPageAsync();
        await orders.GotoAsync($"{OrdersOrigin}/orders/12");
        await orders.BringToFrontAsync();

        // GUI-01: the guides recorded on this site, published first; none of another site's.
        await Assertions.Expect(panel.Locator("#site-heading")).ToHaveTextAsync("For orders.e2e.test", new() { Timeout = 15_000 });
        await Assertions.Expect(panel.Locator("#site-guides .guide-title")).ToHaveTextAsync(["Ship an order", "Refund an order"]);
        await Assertions.Expect(panel.Locator("#site-status")).ToHaveTextAsync("2 guides");
        await Assertions.Expect(panel.Locator($"#site-guides [data-guide-id='{published}'] .badge")).ToHaveTextAsync("Published");
        await Assertions.Expect(panel.Locator($"#site-guides [data-guide-id='{draft}'] .badge")).ToHaveTextAsync("Draft");

        // It follows the person to another tab.
        var finance = await _browser.Context.NewPageAsync();
        await finance.GotoAsync($"{FinanceOrigin}/ledger");
        await finance.BringToFrontAsync();
        await Assertions.Expect(panel.Locator("#site-heading")).ToHaveTextAsync("For finance.e2e.test", new() { Timeout = 15_000 });
        await Assertions.Expect(panel.Locator("#site-guides .guide-title")).ToHaveTextAsync(["Close the books for the month"]);

        // GUI-02: a search of the library, from the keyboard. The full-text index takes a moment to include new guides.
        await panel.BringToFrontAsync();
        var search = panel.GetByRole(AriaRole.Searchbox, new() { Name = "Search the library" });
        var result = panel.Locator($"#results [data-guide-id='{books}'] a");
        var deadline = DateTime.UtcNow.AddSeconds(45);
        do
        {
            await search.FillAsync("books");
            await search.PressAsync("Enter");
            await Assertions.Expect(panel.Locator("#results-status")).Not.ToHaveTextAsync("Loading…");
        }
        while (await result.CountAsync() == 0 && DateTime.UtcNow < deadline && await Delay());

        await Assertions.Expect(result).ToHaveAttributeAsync("aria-label", "Open Close the books for the month in a new tab");
        var opened = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.Contains("/guides/", StringComparison.Ordinal) });
        await result.FocusAsync();
        await panel.Keyboard.PressAsync("Enter");
        (await opened).Url.Should().Be($"{server.BaseUrl}/guides/{books}");

        // Escape clears the search and goes back to the site's guides.
        await search.FocusAsync();
        await search.PressAsync("Escape");
        await Assertions.Expect(panel.Locator("#results-section")).ToBeHiddenAsync();
        _browser.ConsoleErrors.Where(e => e.StartsWith("chrome-extension://", StringComparison.Ordinal)).Should().BeEmpty();
    }

    private static async Task<bool> Delay()
    {
        await Task.Delay(500, TestContext.Current.CancellationToken);
        return true;
    }

    /// <summary>A guide of the owner, recorded on <paramref name="domain"/>, with one step.</summary>
    private static async Task<Guid> SeedAsync(NabuServer server, string title, string domain, GuideStatus status)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NabuDbContext>();
        var owner = await db.Users.Where(u => u.Email == TestAccount.Owner.Email).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        var workspace = await db.WorkspaceMembers.Where(m => m.UserId == owner).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = title, Status = status, SourceDomain = domain, CreatedUtc = now, UpdatedUtc = now };
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return guide.Id;
    }
}
