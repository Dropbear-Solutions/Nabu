using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// NFR-01: recording adds no noticeable lag to clicking: under 50 ms per captured event on the page's main thread.
/// Measured in Chromium with real (trusted) input on a large page. The page times each event itself, from a listener
/// that runs first (registered at load, before the recorder) to one that runs last (the bubble phase on window), so
/// the time includes the recorder's work for the event.
/// </summary>
public sealed class RecordingPerformanceTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string Origin = "https://catalogue.e2e.test";
    private const double BudgetMs = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{Origin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = LargePage() }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Recording_adds_less_than_50_ms_to_each_event_on_a_large_page()
    {
        await ExtensionFlows.ConnectAsync(_browser, fixture.Server, TestAccount.Owner);
        var page = await _browser.Context.NewPageAsync();
        await page.GotoAsync($"{Origin}/catalogue");
        (await page.Locator("*").CountAsync()).Should().BeGreaterThan(20_000, "the page should be large");

        var without = await MeasureAsync(page);
        var popup = await ExtensionFlows.StartRecordingAsync(_browser, page);
        var with = await MeasureAsync(page);
        await Assertions.Expect(popup.Locator("#steps")).ToHaveTextAsync("5", new() { Timeout = 15_000 });
        await ExtensionFlows.DiscardAsync(popup);

        var report = string.Join(", ", with.GroupBy(t => t.Type).Select(g => string.Create(CultureInfo.InvariantCulture,
            $"{g.Key} max {g.Max(t => t.Ms):0.0} ms (without recording {without.Where(w => w.Type == g.Key).Select(w => w.Ms).DefaultIfEmpty().Max():0.0})")));
        TestContext.Current.TestOutputHelper?.WriteLine("NFR-01: " + report);
        with.Select(t => t.Type).Should().Contain(["pointerdown", "click", "focusin", "keydown", "input", "change", "focusout"]);
        with.Should().OnlyContain(t => t.Ms < BudgetMs, $"recording must add under {BudgetMs} ms per event (NFR-01): {report}");
    }

    /// <summary>Clicks a button deep in the list and a panel full of text, types into a field and leaves it, picks an option.</summary>
    private static async Task<List<Timing>> MeasureAsync(IPage page)
    {
        await page.EvaluateAsync("() => { window.timings.length = 0; }");
        await page.Locator("#row-4500 button").ClickAsync();
        await page.Locator("#notes").ClickAsync(new() { Position = new() { X = 5, Y = 5 } });
        await page.Locator("#search").ClickAsync();
        await page.Locator("#search").PressSequentiallyAsync("oak desk", new() { Delay = 20 });
        await page.Keyboard.PressAsync("Tab");
        await page.Locator("#sort").SelectOptionAsync("price");
        await page.Locator("#search").FillAsync(string.Empty);
        var json = await page.EvaluateAsync<string>("() => JSON.stringify(window.timings)");
        return JsonSerializer.Deserialize<List<Timing>>(json, Json)!;
    }

    private sealed record Timing(string Type, double Ms);

    /// <summary>A catalogue with 5,000 rows (over 20,000 elements) and a panel holding about 400 KB of text.</summary>
    private static string LargePage()
    {
        var html = new StringBuilder(
            """
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><title>Catalogue</title></head>
            <body>
              <script>
                window.timings = [];
                const started = {};
                for (const type of ['pointerdown', 'click', 'dblclick', 'focusin', 'input', 'change', 'keydown', 'focusout']) {
                  window.addEventListener(type, () => { started[type] = performance.now(); }, { capture: true });
                  window.addEventListener(type, () => { window.timings.push({ type, ms: performance.now() - started[type] }); });
                }
              </script>
              <header>
                <label for="search">Search</label> <input id="search" name="search">
                <label for="sort">Sort by</label> <select id="sort"><option value="name">Name</option><option value="price">Price</option></select>
              </header>
              <div id="notes">
            """);
        for (var i = 0; i < 2_000; i++)
        {
            html.Append(CultureInfo.InvariantCulture, $"<p>Note {i}: every order over two hundred items is checked by a second person before it is sent to the warehouse.</p>");
        }

        html.Append("</div><main><table><tbody>");
        for (var i = 0; i < 5_000; i++)
        {
            html.Append(CultureInfo.InvariantCulture, $"<tr id=\"row-{i}\"><td><span class=\"name\">Item {i}</span></td><td><span class=\"price\">{i % 97}.99</span></td><td><button type=\"button\">Open item {i}</button></td></tr>");
        }

        return html.Append("</tbody></table></main></body></html>").ToString();
    }
}
