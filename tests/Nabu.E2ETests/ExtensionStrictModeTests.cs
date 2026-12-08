using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// v0.5 acceptance criterion 4 (PRV-04 strict mode, with PRV-05 selector rules; ADR 0047): with strict mode required by
/// the workspace, the extension records a page that shows an email address, a phone number, a card number that passes
/// the Luhn check, an IBAN and an API key (and, in a frame and a web component, another card number and IBAN, CAP-14 and
/// CAP-15). The screenshots the extension uploads, read byte for byte as they reached the server (see
/// <see cref="Uploads"/>), are read with Tesseract: none of the values can be read, while the page's heading can. The step
/// text the extension uploads is masked, and so is the guide's.
/// </summary>
public sealed class ExtensionStrictModeTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string CrmOrigin = "https://crm.e2e.test";
    private const string PayOrigin = "https://pay.e2e.test";

    /// <summary>What must never be readable in what the extension uploads.</summary>
    private static readonly string[] Sensitive =
    [
        "lena.fischer@acmebank.test",
        "+44 20 7946 0958",
        "4111 1111 1111 1111",
        "GB82 WEST 1234 5698 7654 32",
        "ghp_aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5",
        // Typed into a field during the recording.
        "omar.haddad@acmebank.test",
        // In a frame from another site (CAP-14) and in a web component's shadow root (CAP-15).
        "5555 5555 5555 4444",
        "DE89 3704 0044 0532 0130 00",
        // No detector finds this: the workspace's CSS selector rule names it (PRV-05).
        "ORCHID-WALNUT",
    ];

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{CrmOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = CrmPage }));
        await _browser.Context.RouteAsync($"{PayOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = PayFrame }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Strict_mode_blurs_sensitive_data_before_upload_and_masks_step_text()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);

        // The workspace's owner requires strict mode and adds a CSS selector rule, on the Redaction page.
        var admin = await _browser.Context.NewPageAsync();
        await admin.GotoAsync(server.BaseUrl + "/");
        await admin.GetByRole(AriaRole.Button, new() { Name = "Administration", Exact = true }).ClickAsync();
        await admin.Locator("#admin-menu").GetByRole(AriaRole.Link, new() { Name = "Redaction", Exact = true }).ClickAsync();
        await admin.GetByRole(AriaRole.Switch, new() { Name = "Require strict mode" }).CheckAsync();
        await admin.Locator("#recording-form").GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(admin.Locator(".alert-success")).ToContainTextAsync("Settings saved.");
        await admin.Locator("#new-rule-kind").SelectOptionAsync(new SelectOptionValue { Label = "CSS selector" });
        await admin.Locator("#new-rule-name").FillAsync("Account names");
        await admin.Locator("#new-rule-value").FillAsync("#account-name");
        await admin.GetByRole(AriaRole.Button, new() { Name = "Add rule" }).ClickAsync();
        await Assertions.Expect(admin.Locator(".alert-success")).ToContainTextAsync("Rule added.");
        await admin.CloseAsync();

        // Record: the page as it opens, a click on the named element, an email typed into a field, and a click.
        var crm = await _browser.Context.NewPageAsync();
        await crm.GotoAsync($"{CrmOrigin}/customers/7");
        await Assertions.Expect(crm.FrameLocator("#payment").GetByText("5555 5555 5555 4444")).ToBeVisibleAsync();
        var popup = await ExtensionFlows.StartRecordingAsync(_browser, crm);
        await ExtensionFlows.WaitForStepsAsync(popup, 1);
        await crm.BringToFrontAsync();
        await ExtensionFlows.HumanPauseAsync();
        await crm.Locator("#account-name").ClickAsync();
        await ExtensionFlows.HumanPauseAsync();
        await crm.GetByLabel("Contact email").FillAsync("omar.haddad@acmebank.test");
        await crm.Keyboard.PressAsync("Tab");
        await ExtensionFlows.HumanPauseAsync();
        await crm.GetByRole(AriaRole.Button, new() { Name = "Next customer" }).ClickAsync();
        await ExtensionFlows.WaitForStepsAsync(popup, 4);
        var guideId = await ExtensionFlows.StopAndOpenGuideAsync(_browser, popup);

        // What the extension uploaded: four steps, each with its screenshot.
        var uploaded = Uploads.Steps(server);
        uploaded.Should().HaveCount(4);
        uploaded.Should().OnlyContain(s => s.Image != null && s.Image.Length > 1000, "every step has a screenshot");

        // PRV-04: Tesseract reads the page's heading in every screenshot, and none of the sensitive values in any.
        var read = new List<string>();
        foreach (var (step, index) in uploaded.Select((s, i) => (s, i)))
        {
            if (Environment.GetEnvironmentVariable("NABU_E2E_SCREENSHOTS") is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
                await File.WriteAllBytesAsync(Path.Combine(folder, $"strict-mode-upload-{index + 1}.png"), step.Image!, TestContext.Current.CancellationToken);
            }

            var text = await Uploads.ReadTextAsync(step.Image!);
            read.Add(text);
            Uploads.Normalise(text).Should().Contain("QUARTERLY", "the screenshot is readable where nothing is sensitive");
        }

        foreach (var value in Sensitive)
        {
            var normalised = Uploads.Normalise(value);
            var pieces = Enumerable.Range(0, Math.Max(1, normalised.Length - 7)).Select(i => normalised.Substring(i, Math.Min(8, normalised.Length - i))).ToList();
            foreach (var text in read.Select(Uploads.Normalise))
            {
                pieces.Where(text.Contains).Should().BeEmpty($"no part of {value} may be readable in an uploaded screenshot");
            }
        }

        // The step text the extension uploaded is masked on the computer: the email typed, and the element the rule names.
        var events = uploaded.Select(s => s.Event).ToList();
        var json = string.Join('\n', events.Select(e => e.GetRawText()));
        foreach (var value in Sensitive)
        {
            json.Should().NotContain(value);
        }

        var typed = events.Single(e => e.GetProperty("type").GetString() == "input");
        typed.GetProperty("value").GetString().Should().Be("••••••");
        var named = events.First(e => e.GetProperty("type").GetString() == "click");
        named.GetProperty("target").TryGetProperty("label", out _).Should().BeFalse("the text of what a selector rule names is left out");

        // And so is the guide's.
        var steps = await Uploads.StepTextsAsync(server, guideId);
        steps.Should().Contain(s => s.StartsWith("Type \"••••••\" into Contact email", StringComparison.Ordinal));
        string.Join('\n', steps).Should().NotContain("acmebank").And.NotContain("ORCHID");
        _browser.ConsoleErrors.Where(e => e.StartsWith("chrome-extension://", StringComparison.Ordinal)).Should().BeEmpty();
    }

    /// <summary>A customer record with sensitive data in plain text, in a frame from another site and in a web component.</summary>
    private const string CrmPage =
        """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <title>Customer record</title>
          <style>
            html { background: #ffffff; }
            body { font-family: Arial, Helvetica, sans-serif; font-size: 24px; margin: 20px 28px; color: #111111; }
            h1 { font-size: 34px; margin: 0 0 12px; }
            p { margin: 6px 0; }
            input, button { font-size: 22px; }
            iframe { border: 0; width: 620px; height: 56px; display: block; }
          </style>
        </head>
        <body>
          <h1>Quarterly expenses review</h1>
          <p>Email: lena.fischer@acmebank.test</p>
          <p>Phone: +44 20 7946 0958</p>
          <p>Card: 4111 1111 1111 1111</p>
          <p>IBAN: GB82 WEST 1234 5698 7654 32</p>
          <p>Key: ghp_aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5</p>
          <p>Account: <span id="account-name">ORCHID-WALNUT</span></p>
          <iframe id="payment" src="https://pay.e2e.test/card" title="Payment card"></iframe>
          <bank-details></bank-details>
          <p><label for="contact">Contact email</label> <input id="contact" size="28"></p>
          <button type="button">Next customer</button>
          <script>
            customElements.define('bank-details', class extends HTMLElement {
              connectedCallback() {
                this.attachShadow({ mode: 'open' }).innerHTML = '<p style="margin: 6px 0">Refund to: DE89 3704 0044 0532 0130 00</p>';
              }
            });
          </script>
        </body>
        </html>
        """;

    /// <summary>A payment frame from another site (CAP-14).</summary>
    private const string PayFrame =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Card</title>
        <style>html { background: #ffffff; } body { font-family: Arial, Helvetica, sans-serif; font-size: 24px; margin: 6px 0; color: #111111; }</style></head>
        <body><span>Saved card: 5555 5555 5555 4444</span></body>
        </html>
        """;
}
