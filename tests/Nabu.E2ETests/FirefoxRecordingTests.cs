using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using OpenQA.Selenium;
using OpenQA.Selenium.Interactions;

namespace Nabu.E2ETests;

/// <summary>
/// v1.0 acceptance criterion 11 in Firefox (CAP-19, ADR 0048): what <see cref="ExtensionRecordingTests"/> and
/// <see cref="ExtensionFramesAndSitesTests"/> prove in Chromium and Edge, with the extension's Firefox build, driven with
/// Selenium WebDriver and geckodriver (<see cref="Firefox"/>). A countdown that Esc cancels, the recording indicator kept
/// out of every screenshot, a shortcut, tabs (CAP-11, CAP-12, CAP-13, CAP-26); a frame from another site, open and closed
/// Shadow DOM (CAP-14, CAP-15); a site the person blocked (CAP-16). The pages are on sites of their own, which Firefox
/// finds on this computer (<see cref="TestSites"/>). Without Firefox and geckodriver the tests are skipped on a
/// developer's computer, and fail in CI.
/// </summary>
public sealed class FirefoxRecordingTests(FirefoxServerFixture fixture) : IClassFixture<FirefoxServerFixture>
{
    private const string ExpensesHost = "expenses.e2e.test";
    private const string ReportsHost = "reports.e2e.test";
    private const string OrdersHost = "orders.e2e.test";
    private const string PayHost = "pay.e2e.test";
    private const string BlockedHost = "www.blocked.e2e.test";

    private const string ExpensesBackground = "#fdf1d6";
    private const string ReportsBackground = "#d6e8fd";
    private const string OrdersBackground = "#eef6ee";

    /// <summary>The colour of the recording indicator (CAP-13): Bootstrap's dark grey.</summary>
    private static readonly SkiaSharp.SKColor DarkPixel = new(0x21, 0x25, 0x29);

    /// <summary>
    /// CAP-11, CAP-12, CAP-13 and CAP-26 in Firefox: a 3-2-1 countdown that Esc cancels, the indicator in the page, a
    /// shortcut the page handles itself, a move to a tab that was already open and back, and a screenshot on request.
    /// Every screenshot is of the tab its step happened in, and none shows the indicator.
    /// </summary>
    [Fact]
    public async Task Follows_tabs_records_a_shortcut_and_keeps_the_indicator_out_of_every_screenshot_in_Firefox()
    {
        var (firefoxPath, driverPath) = FirefoxFlows.FindOrSkip("Firefox tabs and shortcuts");
        var server = fixture.Server;
        using var sites = new TestSites(new() { [ExpensesHost] = ExpensesPage, [ReportsHost] = ReportsPage });
        using var firefox = Firefox.Launch(firefoxPath, driverPath, sites.Hosts);
        var driver = firefox.Driver;
        var (extension, _) = await FirefoxFlows.ConnectAsync(driver, server, TestAccount.Owner);

        // The report is open in a tab before recording starts; the expenses app in the next one.
        driver.Navigate().GoToUrl(sites.Url(ReportsHost, "/q4"));
        var reports = driver.CurrentWindowHandle;
        driver.SwitchTo().NewWindow(WindowType.Tab);
        driver.Navigate().GoToUrl(sites.Url(ExpensesHost, "/expenses"));
        var app = driver.CurrentWindowHandle;
        var uploadedBefore = Uploads.Steps(server).Count;
        var startedUtc = DateTime.UtcNow;

        // CAP-13: the countdown shows in the page and Esc cancels it: nothing is recorded, and the page never sees the Esc.
        driver.SwitchTo().Window(extension);
        FirefoxFlows.Command(driver, "nabu/start", tabUrl: sites.Url(ExpensesHost, "/"), countdown: true).Should().BeNull();
        driver.SwitchTo().Window(app);
        await Firefox.WaitAsync(() => driver.FindElements(By.TagName("nabu-recorder-overlay")).Count == 1, "the countdown");
        new Actions(driver).SendKeys(Keys.Escape).Perform();
        await Firefox.WaitAsync(() => driver.FindElements(By.TagName("nabu-recorder-overlay")).Count == 0, "the countdown gone");
        driver.FindElement(By.Id("status")).Text.Should().BeEmpty("the page never saw the Esc");
        driver.SwitchTo().Window(extension);
        FirefoxFlows.Recording(driver).Should().BeNull("Esc cancelled the recording before it started");

        // Recording starts when the countdown ends.
        FirefoxFlows.Command(driver, "nabu/start", tabUrl: sites.Url(ExpensesHost, "/"), countdown: true).Should().BeNull();
        driver.SwitchTo().Window(app);
        await FirefoxFlows.WaitForStepsAsync(driver, extension, 1);
        await FirefoxFlows.HumanPauseAsync();

        // The indicator is on screen: a dark pill in the bottom right corner of the page.
        using (var shown = SkiaSharp.SKBitmap.Decode(((ITakesScreenshot)driver).GetScreenshot().AsByteArray))
        {
            IndicatorArea(shown).Should().Contain(DarkPixel, "the recording indicator shows while recording");
        }

        driver.FindElement(By.Id("new-expense")).Click();
        await FirefoxFlows.HumanPauseAsync();

        // CAP-26: a shortcut the page handles itself.
        new Actions(driver).KeyDown(Keys.Control).SendKeys("s").KeyUp(Keys.Control).Perform();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("status")).Text == "Draft saved", "the page's own shortcut");
        await FirefoxFlows.HumanPauseAsync();

        // CAP-11: to the tab that was already open, where the person clicks; then back.
        driver.SwitchTo().Window(reports);
        await FirefoxFlows.HumanPauseAsync();
        driver.FindElement(By.Id("export")).Click();
        await FirefoxFlows.HumanPauseAsync();
        driver.SwitchTo().Window(app);
        await FirefoxFlows.HumanPauseAsync();

        // CAP-12: a screenshot step taken on request (the popup's button, as the hotkey does).
        driver.SwitchTo().Window(extension);
        FirefoxFlows.Command(driver, "nabu/screenshot").Should().BeNull();
        await FirefoxFlows.WaitForStepsAsync(driver, extension, 7);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        FirefoxFlows.Command(driver, "nabu/stop").Should().BeNull();

        var guideId = await GuideAsync(server, startedUtc);
        (await Uploads.StepTextsAsync(server, guideId)).Select(s => s.Split(" | ")[0]).Should().Equal(
            "Go to Expenses",
            "Click the New expense button",
            "Press Ctrl+S",
            "Switch to tab: Q4 report",
            "Click the Export button",
            "Switch to tab: Expenses",
            "Look at Expenses");

        // Every screenshot is of the tab its step happened in, and none shows the countdown or the indicator.
        var uploaded = Uploads.Steps(server).Skip(uploadedBefore).Where(s => s.Image != null).ToList();
        uploaded.Should().HaveCountGreaterThanOrEqualTo(6);
        foreach (var step in uploaded)
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(step.Image!);
            var expected = new Uri(step.Event.GetProperty("url").GetString()!).Host == ReportsHost ? ReportsBackground : ExpensesBackground;
            CornerColour(bitmap).Should().Be(expected, $"the screenshot of the {step.Event.GetProperty("type").GetString()} step is of its tab");
            IndicatorArea(bitmap).Should().NotContain(DarkPixel, "the indicator is hidden before every screenshot (CAP-13)");
        }

        uploaded.Count(s => CornerColourOf(s.Image!) == ReportsBackground).Should().Be(2, "the switch to the report and the click there");
    }

    /// <summary>
    /// CAP-14 and CAP-15 in Firefox: clicks and typing in a frame from another site and in a web component are recorded
    /// with their own labels and with selectors that reach into the frame or the shadow root, with boxes in the page's
    /// coordinates; a closed shadow root is recorded as its host.
    /// </summary>
    [Fact]
    public async Task Records_in_a_frame_from_another_site_and_in_web_components_in_Firefox()
    {
        var (firefoxPath, driverPath) = FirefoxFlows.FindOrSkip("Firefox frames and Shadow DOM");
        var server = fixture.Server;
        using var sites = new TestSites(new() { [OrdersHost] = OrdersPage(PayHost), [PayHost] = PayPage });
        using var firefox = Firefox.Launch(firefoxPath, driverPath, sites.Hosts);
        var driver = firefox.Driver;
        var (extension, page) = await FirefoxFlows.ConnectAsync(driver, server, TestAccount.Owner);

        driver.Navigate().GoToUrl(sites.Url(OrdersHost, "/orders/12"));
        var pageUrl = driver.Url;
        driver.SwitchTo().Frame("payment");
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("pay")).Displayed, "the payment frame");
        driver.SwitchTo().DefaultContent();
        var uploadedBefore = Uploads.Steps(server).Count;
        var startedUtc = DateTime.UtcNow;

        driver.SwitchTo().Window(extension);
        FirefoxFlows.Command(driver, "nabu/start", tabUrl: sites.Url(OrdersHost, "/")).Should().BeNull();
        driver.SwitchTo().Window(page);
        await FirefoxFlows.WaitForStepsAsync(driver, extension, 1);
        await FirefoxFlows.HumanPauseAsync();

        driver.FindElement(By.XPath("//button[normalize-space()='Open order']")).Click();
        await FirefoxFlows.HumanPauseAsync();
        driver.SwitchTo().Frame("payment");
        driver.FindElement(By.Id("holder")).SendKeys("Ada Lovelace" + Keys.Tab);
        await FirefoxFlows.HumanPauseAsync();
        driver.FindElement(By.Id("pay")).Click();
        await FirefoxFlows.HumanPauseAsync();
        driver.SwitchTo().DefaultContent();
        var form = driver.FindElement(By.TagName("order-form")).GetShadowRoot();
        form.FindElement(By.CssSelector("#ref")).SendKeys("PO-17" + Keys.Tab);
        await FirefoxFlows.HumanPauseAsync();
        form.FindElement(By.CssSelector("#submit")).Click();
        await FirefoxFlows.HumanPauseAsync();
        // A closed shadow root: the page (and WebDriver) can only reach its host.
        driver.FindElement(By.TagName("secure-widget")).Click();
        await FirefoxFlows.WaitForStepsAsync(driver, extension, 7);
        driver.SwitchTo().Window(extension);
        FirefoxFlows.Command(driver, "nabu/stop").Should().BeNull();

        var guideId = await GuideAsync(server, startedUtc);
        (await Uploads.StepTextsAsync(server, guideId)).Select(s => s.Split(" | ")[0]).Should().Equal(
            "Go to Orders",
            "Click the Open order button",
            "Type \"Ada Lovelace\" into Cardholder",
            "Click the Pay now button",
            "Type \"PO-17\" into Reference",
            "Click the Submit order button",
            "Click Confirm payment");

        // What the extension uploaded: the frame's steps on the page the person saw, with boxes on the page.
        var events = Uploads.Steps(server).Skip(uploadedBefore).Select(s => s.Event).ToList();
        events.Should().HaveCount(7);
        JsonElement Target(int index) => events[index].GetProperty("target");
        events[2].GetProperty("url").GetString().Should().Be(pageUrl);
        events[2].GetProperty("title").GetString().Should().Be("Orders");
        Target(2).GetProperty("selector").GetString().Should().Be("#payment >>> #holder");
        Target(3).GetProperty("selector").GetString().Should().Be("#payment >>> #pay");
        var pay = Target(3).GetProperty("boundingBox");
        pay.GetProperty("x").GetDouble().Should().BeInRange(Frame.Left, Frame.Left + Frame.Width);
        pay.GetProperty("y").GetDouble().Should().BeInRange(Frame.Top, Frame.Top + Frame.Height);
        Target(4).GetProperty("selector").GetString().Should().EndWith("order-form >>> #ref");
        Target(5).GetProperty("label").GetString().Should().Be("Submit order");
        Target(6).GetProperty("tag").GetString().Should().Be("secure-widget");
    }

    /// <summary>
    /// CAP-16 (ADR 0076) in Firefox: a site the person blocked in the extension's settings is never recorded, followed or
    /// captured. Recording cannot start there; while the person is on it, recording pauses itself and a banner in the page
    /// says why; leaving it takes the banner away and recording carries on.
    /// </summary>
    [Fact]
    public async Task Never_records_follows_or_captures_a_site_the_person_blocked_in_Firefox()
    {
        var (firefoxPath, driverPath) = FirefoxFlows.FindOrSkip("Firefox blocked sites");
        var server = fixture.Server;
        using var sites = new TestSites(new() { [OrdersHost] = OrdersPage(PayHost), [PayHost] = PayPage, [BlockedHost] = BlockedPage });
        using var firefox = Firefox.Launch(firefoxPath, driverPath, sites.Hosts);
        var driver = firefox.Driver;
        var (extension, page) = await FirefoxFlows.ConnectAsync(driver, server, TestAccount.Owner);

        // The person's own list, in the extension's settings.
        driver.SwitchTo().Window(extension);
        driver.FindElement(By.Id("blocked-sites")).SendKeys("*.blocked.e2e.test");
        driver.FindElement(By.CssSelector("#privacy-form button[type=submit]")).Click();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("message")).Text.StartsWith("Saved.", StringComparison.Ordinal), "the saved settings");
        driver.Navigate().Refresh();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("blocked-sites")).GetDomProperty("value") == "*.blocked.e2e.test", "the kept list");

        driver.SwitchTo().Window(page);
        driver.Navigate().GoToUrl(sites.Url(BlockedHost, "/accounts"));
        var blocked = driver.CurrentWindowHandle;
        driver.SwitchTo().Window(extension);
        FirefoxFlows.Command(driver, "nabu/start", tabUrl: sites.Url(BlockedHost, "/")).Should().Contain("does not record on this site");

        driver.SwitchTo().Window(page);
        driver.SwitchTo().NewWindow(WindowType.Tab);
        driver.Navigate().GoToUrl(sites.Url(OrdersHost, "/orders/12"));
        var orders = driver.CurrentWindowHandle;
        var uploadedBefore = Uploads.Steps(server).Count;
        var startedUtc = DateTime.UtcNow;
        driver.SwitchTo().Window(extension);
        FirefoxFlows.Command(driver, "nabu/start", tabUrl: sites.Url(OrdersHost, "/")).Should().BeNull();
        driver.SwitchTo().Window(orders);
        await FirefoxFlows.WaitForStepsAsync(driver, extension, 1);
        await FirefoxFlows.HumanPauseAsync();
        driver.FindElement(By.XPath("//button[normalize-space()='Open order']")).Click();
        await FirefoxFlows.HumanPauseAsync();

        // To the blocked site and back: nothing of it is followed or captured. While there, recording pauses itself and
        // a banner in the page says why. (The extension's own tab is not looked at meanwhile: going to it is leaving
        // the blocked site, which carries on recording.)
        driver.SwitchTo().Window(blocked);
        await Firefox.WaitAsync(() => driver.FindElements(By.TagName("nabu-site-banner")).Count == 1, "the banner on the blocked site", seconds: 10);
        await FirefoxFlows.HumanPauseAsync();
        driver.FindElement(By.XPath("//button[normalize-space()='Transfer']")).Click();
        await FirefoxFlows.HumanPauseAsync();

        // Back to the orders, where recording carries on.
        driver.SwitchTo().Window(orders);
        await FirefoxFlows.HumanPauseAsync();
        driver.SwitchTo().Window(extension);
        var recording = FirefoxFlows.Recording(driver)!.Value;
        recording.GetProperty("phase").GetString().Should().Be("recording");
        recording.TryGetProperty("pausedOnSite", out _).Should().BeFalse("the person left the blocked site");
        driver.SwitchTo().Window(orders);
        await FirefoxFlows.HumanPauseAsync();
        driver.FindElement(By.XPath("//button[normalize-space()='Open order']")).Click();
        await FirefoxFlows.WaitForStepsAsync(driver, extension, 3);
        driver.SwitchTo().Window(extension);
        FirefoxFlows.Command(driver, "nabu/stop").Should().BeNull();

        var guideId = await GuideAsync(server, startedUtc);
        (await Uploads.StepTextsAsync(server, guideId)).Select(s => s.Split(" | ")[0]).Should().Equal(
            "Go to Orders", "Click the Open order button", "Click the Open order button");
        var uploaded = Uploads.Steps(server).Skip(uploadedBefore).ToList();
        uploaded.Select(s => s.Event.GetRawText()).Should().NotContain(e => e.Contains("blocked.e2e.test", StringComparison.Ordinal));
        uploaded.Where(s => s.Image != null).Should().OnlyContain(s => CornerColourOf(s.Image!) == OrdersBackground, "every screenshot is of the orders page");
    }

    /// <summary>The guide made from the test's recording: the tests of this class share a server, one at a time.</summary>
    private static async Task<Guid> GuideAsync(NabuServer server, DateTime startedUtc)
    {
        Guid guideId = Guid.Empty;
        await Firefox.WaitAsync(() => (guideId = GuideSinceAsync(server, startedUtc).GetAwaiter().GetResult()) != Guid.Empty, "the guide", seconds: 90);
        return guideId;
    }

    private static async Task<Guid> GuideSinceAsync(NabuServer server, DateTime startedUtc)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        return await db.Guides.Where(g => g.CreatedUtc > startedUtc).OrderByDescending(g => g.CreatedUtc).Select(g => g.Id).FirstOrDefaultAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The pixels of the bottom right corner of a screenshot, where the recording indicator is drawn.</summary>
    private static List<SkiaSharp.SKColor> IndicatorArea(SkiaSharp.SKBitmap bitmap)
    {
        var pixels = new List<SkiaSharp.SKColor>();
        for (var y = Math.Max(0, bitmap.Height - 70); y < bitmap.Height - 4; y += 2)
        {
            for (var x = Math.Max(0, bitmap.Width - 420); x < bitmap.Width - 4; x += 2)
            {
                pixels.Add(bitmap.GetPixel(x, y));
            }
        }

        return pixels;
    }

    private static string CornerColour(SkiaSharp.SKBitmap bitmap)
    {
        var pixel = bitmap.GetPixel(1, 1);
        return $"#{pixel.Red:x2}{pixel.Green:x2}{pixel.Blue:x2}";
    }

    private static string CornerColourOf(byte[] image)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(image);
        return CornerColour(bitmap);
    }

    /// <summary>Where the payment frame is drawn on the orders page, in CSS pixels (see <see cref="OrdersPage"/>).</summary>
    private static readonly (int Left, int Top, int Width, int Height) Frame = (600, 120, 400, 200);

    /// <summary>The expenses app of <see cref="ExtensionRecordingTests"/>, with its own shortcut (CAP-26).</summary>
    private const string ExpensesPage =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Expenses</title><style>html { background: #fdf1d6; }</style></head>
        <body>
          <main>
            <p id="status" role="status"></p>
            <h1>Expenses</h1>
            <button type="button" id="new-expense">New expense</button>
            <form id="form" hidden>
              <h2>New expense</h2>
              <p><label for="merchant">Merchant</label> <input id="merchant" name="merchant"></p>
            </form>
          </main>
          <script>
            document.getElementById('new-expense').addEventListener('click', () => {
              document.getElementById('form').hidden = false;
              history.pushState({}, '', '/expenses/new');
            });
            document.addEventListener('keydown', (event) => {
              if (event.ctrlKey && event.key === 's') {
                event.preventDefault();
                document.getElementById('status').textContent = 'Draft saved';
              } else if (event.key === 'Escape') {
                document.getElementById('status').textContent = 'Escape';
              }
            });
          </script>
        </body>
        </html>
        """;

    /// <summary>A second app, already open in another tab when recording starts (CAP-11).</summary>
    private const string ReportsPage =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Q4 report</title><style>html { background: #d6e8fd; }</style></head>
        <body>
          <main>
            <h1>Q4 report</h1>
            <button type="button" id="export" onclick="this.textContent = 'Exported'">Export</button>
          </main>
        </body>
        </html>
        """;

    /// <summary>An orders page with a payment frame from another site, a web component and one with a closed shadow root.</summary>
    private static string OrdersPage(string payHost) =>
        """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <title>Orders</title>
          <style>
            html { background: #eef6ee; }
            body { font-family: Arial, Helvetica, sans-serif; margin: 20px; }
            iframe { position: absolute; left: 600px; top: 120px; width: 400px; height: 200px; border: 0; background: #ffffff; }
          </style>
        </head>
        <body>
          <h1>Orders</h1>
          <p><button type="button">Open order</button></p>
          <order-form></order-form>
          <p><secure-widget aria-label="Confirm payment"></secure-widget></p>
          <iframe id="payment" name="payment" title="Payment"></iframe>
          <script>
            // The frame is on the other site, on the same port as this page.
            document.getElementById('payment').src = 'http://PAY_HOST:' + location.port + '/form';
            customElements.define('order-form', class extends HTMLElement {
              connectedCallback() {
                this.attachShadow({ mode: 'open' }).innerHTML =
                  '<p><label for="ref">Reference</label> <input id="ref"></p><button type="button" id="submit">Submit order</button>';
              }
            });
            customElements.define('secure-widget', class extends HTMLElement {
              connectedCallback() {
                this.attachShadow({ mode: 'closed' }).innerHTML = '<button type="button">Confirm</button>';
              }
            });
          </script>
        </body>
        </html>
        """.Replace("PAY_HOST", payHost, StringComparison.Ordinal);

    /// <summary>The payment frame, from another site (CAP-14).</summary>
    private const string PayPage =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Payment</title><style>body { font-family: Arial, Helvetica, sans-serif; margin: 10px; }</style></head>
        <body>
          <p><label for="holder">Cardholder</label> <input id="holder"></p>
          <button type="button" id="pay">Pay now</button>
        </body>
        </html>
        """;

    /// <summary>A site the person blocked (CAP-16).</summary>
    private const string BlockedPage =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Bank</title><style>html { background: #fde2e2; }</style></head>
        <body><h1>Bank</h1><button type="button">Transfer</button></body>
        </html>
        """;
}
