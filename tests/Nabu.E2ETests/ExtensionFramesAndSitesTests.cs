using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// CAP-14, CAP-15 and CAP-16 (ADR 0046) with the real extension: clicks and typing in a frame from another site and in
/// a web component are recorded with their own labels, selectors that reach into the frame or the shadow root, and
/// boxes in the page's coordinates, so highlights land on the screenshot; a closed shadow root is recorded as its host.
/// A site the person blocked in the extension's options is never recorded, followed or captured.
/// </summary>
public sealed class ExtensionFramesAndSitesTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string OrdersOrigin = "https://orders.e2e.test";
    private const string PayOrigin = "https://pay.e2e.test";
    private const string BlockedOrigin = "https://www.blocked.e2e.test";

    /// <summary>Where the payment frame is drawn on the orders page, in CSS pixels (see <see cref="OrdersPage"/>).</summary>
    private static readonly (int Left, int Top, int Width, int Height) Frame = (600, 120, 400, 200);

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{OrdersOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = OrdersPage }));
        await _browser.Context.RouteAsync($"{PayOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = PayPage }));
        await _browser.Context.RouteAsync($"{BlockedOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = BlockedPage }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Records_in_a_frame_from_another_site_and_in_web_components()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);
        var orders = await _browser.Context.NewPageAsync();
        await orders.GotoAsync($"{OrdersOrigin}/orders/12");
        await Assertions.Expect(orders.FrameLocator("#payment").GetByRole(AriaRole.Button, new() { Name = "Pay now" })).ToBeVisibleAsync();
        // The tests of this class share a server: only this test's uploads count.
        var uploadedBefore = Uploads.Steps(server).Count;
        var popup = await ExtensionFlows.StartRecordingAsync(_browser, orders);
        await ExtensionFlows.WaitForStepsAsync(popup, 1);
        await orders.BringToFrontAsync();

        await ExtensionFlows.HumanPauseAsync();
        await orders.GetByRole(AriaRole.Button, new() { Name = "Open order" }).ClickAsync();
        await ExtensionFlows.HumanPauseAsync();
        var payment = orders.FrameLocator("#payment");
        await payment.GetByLabel("Cardholder").FillAsync("Ada Lovelace");
        await orders.Keyboard.PressAsync("Tab");
        await ExtensionFlows.HumanPauseAsync();
        await payment.GetByRole(AriaRole.Button, new() { Name = "Pay now" }).ClickAsync();
        await ExtensionFlows.HumanPauseAsync();
        await orders.GetByLabel("Reference").FillAsync("PO-17");
        await orders.Keyboard.PressAsync("Tab");
        await ExtensionFlows.HumanPauseAsync();
        await orders.GetByRole(AriaRole.Button, new() { Name = "Submit order" }).ClickAsync();
        await ExtensionFlows.HumanPauseAsync();
        // A closed shadow root: the page (and Playwright) can only reach its host.
        await orders.Locator("secure-widget").ClickAsync();
        await ExtensionFlows.WaitForStepsAsync(popup, 7);
        var guideId = await ExtensionFlows.StopAndOpenGuideAsync(_browser, popup);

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
        events[2].GetProperty("url").GetString().Should().Be($"{OrdersOrigin}/orders/12");
        events[2].GetProperty("title").GetString().Should().Be("Orders");
        Target(2).GetProperty("selector").GetString().Should().Be("#payment >>> #holder");
        Target(3).GetProperty("selector").GetString().Should().Be("#payment >>> #pay");
        var pay = Target(3).GetProperty("boundingBox");
        pay.GetProperty("x").GetDouble().Should().BeInRange(Frame.Left, Frame.Left + Frame.Width);
        pay.GetProperty("y").GetDouble().Should().BeInRange(Frame.Top, Frame.Top + Frame.Height);
        Target(4).GetProperty("selector").GetString().Should().EndWith("order-form >>> #ref");
        Target(5).GetProperty("label").GetString().Should().Be("Submit order");
        Target(6).GetProperty("tag").GetString().Should().Be("secure-widget");

        // CAP-07: the highlight of the click in the frame is drawn where the frame is on the screenshot.
        var highlight = await HighlightAsync(guideId, "Click the Pay now button");
        highlight.X.Should().BeInRange(Frame.Left, Frame.Left + Frame.Width);
        highlight.Y.Should().BeInRange(Frame.Top, Frame.Top + Frame.Height);
        _browser.ConsoleErrors.Where(e => e.StartsWith("chrome-extension://", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public async Task Never_records_follows_or_captures_a_site_the_person_blocked()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);

        // CAP-16: the person's own list, in the extension's options.
        var options = await _browser.Context.NewPageAsync();
        await options.GotoAsync(_browser.ExtensionUrl("options/options.html"));
        await options.GetByLabel("Sites never recorded").FillAsync("*.blocked.e2e.test");
        await options.Locator("#privacy-form").GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(options.Locator("#message")).ToContainTextAsync("Saved.");
        await options.ReloadAsync();
        await Assertions.Expect(options.GetByLabel("Sites never recorded")).ToHaveValueAsync("*.blocked.e2e.test");

        var blocked = await _browser.Context.NewPageAsync();
        await blocked.GotoAsync($"{BlockedOrigin}/accounts");
        await blocked.BringToFrontAsync();
        (await ExtensionFlows.TryStartAsync(options, BlockedOrigin)).Should().Contain("does not record on this site");

        var orders = await _browser.Context.NewPageAsync();
        await orders.GotoAsync($"{OrdersOrigin}/orders/12");
        var uploadedBefore = Uploads.Steps(server).Count;
        var popup = await ExtensionFlows.StartRecordingAsync(_browser, orders);
        await ExtensionFlows.WaitForStepsAsync(popup, 1);
        await orders.BringToFrontAsync();
        await ExtensionFlows.HumanPauseAsync();
        await orders.GetByRole(AriaRole.Button, new() { Name = "Open order" }).ClickAsync();
        await ExtensionFlows.HumanPauseAsync();

        // To the blocked site and back: nothing of it is followed or captured, and coming back is no switch either, as the
        // recording never left the orders page. ADR 0076: while there, recording pauses itself and a banner in the page
        // says why; leaving the site takes the banner away and recording carries on.
        await blocked.BringToFrontAsync();
        await Assertions.Expect(blocked.Locator("nabu-site-banner")).ToHaveCountAsync(1, new() { Timeout = 10_000 });
        await Assertions.Expect(popup.Locator("#state")).ToHaveTextAsync("Paused on a blocked site");
        await ExtensionFlows.HumanPauseAsync();
        await blocked.GetByRole(AriaRole.Button, new() { Name = "Transfer" }).ClickAsync();
        await ExtensionFlows.HumanPauseAsync();
        await orders.BringToFrontAsync();
        await Assertions.Expect(blocked.Locator("nabu-site-banner")).ToHaveCountAsync(0, new() { Timeout = 10_000 });
        await Assertions.Expect(popup.Locator("#state")).ToHaveTextAsync("Recording");
        await ExtensionFlows.HumanPauseAsync();
        await orders.GetByRole(AriaRole.Button, new() { Name = "Open order" }).ClickAsync();
        await ExtensionFlows.WaitForStepsAsync(popup, 3);
        var guideId = await ExtensionFlows.StopAndOpenGuideAsync(_browser, popup);

        var steps = (await Uploads.StepTextsAsync(server, guideId)).Select(s => s.Split(" | ")[0]).ToList();
        steps.Should().Equal("Go to Orders", "Click the Open order button", "Click the Open order button");
        var uploaded = Uploads.Steps(server).Skip(uploadedBefore).ToList();
        uploaded.Select(s => s.Event.GetRawText()).Should().NotContain(e => e.Contains("blocked.e2e.test", StringComparison.Ordinal));
        uploaded.Where(s => s.Image != null).Should().OnlyContain(s => CornerColour(s.Image!) == OrdersBackground, "every screenshot is of the orders page");
    }

    /// <summary>A step's highlight in image pixels.</summary>
    private async Task<(int X, int Y)> HighlightAsync(Guid guideId, string instruction)
    {
        await using var connection = new SqlConnection(fixture.Server.Services.DatabaseConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand("SELECT CAST(JSON_VALUE(ViewJson, '$.highlight.x') AS int), CAST(JSON_VALUE(ViewJson, '$.highlight.y') AS int) FROM Steps WHERE GuideId = @id AND InstructionText = @text", connection);
        command.Parameters.AddWithValue("@id", guideId);
        command.Parameters.AddWithValue("@text", instruction);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        (await reader.ReadAsync(TestContext.Current.CancellationToken)).Should().BeTrue(instruction);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private static string CornerColour(byte[] png)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(png);
        var pixel = bitmap.GetPixel(1, 1);
        return $"#{pixel.Red:x2}{pixel.Green:x2}{pixel.Blue:x2}";
    }

    private const string OrdersBackground = "#eef6ee";

    /// <summary>An orders page with a payment frame from another site, a web component and one with a closed shadow root.</summary>
    private const string OrdersPage =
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
          <iframe id="payment" src="https://pay.e2e.test/form" title="Payment"></iframe>
          <script>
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
        """;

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
