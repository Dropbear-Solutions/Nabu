using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// CAP-01 to CAP-08, CAP-17, CAP-25, SEC-09 and PRV-01 end to end: the extension is set up against a real server,
/// signs in through the server's own sign-in page, records a process on a web page, uploads it, and the server turns
/// it into a guide. A password typed during the recording appears nowhere: not in the extension's storage, the
/// requests it sends, the database, the stored files or the log.
/// </summary>
public sealed class ExtensionRecordingTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string AppOrigin = "https://expenses.e2e.test";
    private const string ReportsOrigin = "https://reports.e2e.test";
    private const string Secret = "E2E-Sentinel-Pa55word-91c4";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{AppOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = ExpensesApp }));
        await _browser.Context.RouteAsync($"{ReportsOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = ReportsApp }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Records_a_process_and_creates_a_guide_without_ever_keeping_the_password()
    {
        var server = fixture.Server;
        var account = TestAccount.Owner;
        // The tests of this class share a server: whichever runs first sets it up.
        var web = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(web, server, account);
        await web.CloseAsync();

        // CAP-25: the options page asks for the server address and checks it is a Nabu server.
        var options = await _browser.Context.NewPageAsync();
        await options.GotoAsync(_browser.ExtensionUrl("options/options.html"));
        await Assertions.Expect(options.Locator("#redirect-setting")).ToContainTextAsync(fixture.Server.ExtensionRedirectUri!);
        await options.Locator("#server-url").FillAsync(server.BaseUrl);
        await options.GetByRole(AriaRole.Button, new() { Name = "Add server" }).ClickAsync();
        await Assertions.Expect(options.Locator("#message")).ToContainTextAsync("Connected to");

        // SEC-09: sign-in happens on the server's own page (authorization code + PKCE); the extension never sees
        // the password. The person is already signed in to the server here, so the flow completes on its own.
        await SignInThroughServerAsync(options, account);
        await Assertions.Expect(options.Locator("#user-name")).ToHaveTextAsync(account.DisplayName);
        await Assertions.Expect(options.Locator("#workspace option:checked")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(account.WorkspaceName));

        // CAP-01: start recording the expenses app, at its sign-in page, from the popup.
        var app = await _browser.Context.NewPageAsync();
        await app.GotoAsync($"{AppOrigin}/login");
        var popup = await _browser.Context.NewPageAsync();
        await popup.GotoAsync(_browser.ExtensionUrl("popup/popup.html"));
        await Assertions.Expect(popup.Locator("#start")).ToBeVisibleAsync();

        // The toolbar popup records the active tab; opened as a page here, it names the tab instead. The recorded
        // tab is in front, as it is when someone clicks the toolbar button on it.
        await app.BringToFrontAsync();
        var started = await popup.EvaluateAsync<string?>(
            """
            async (origin) => {
              const [tab] = await chrome.tabs.query({ url: origin + '/*' });
              const reply = await chrome.runtime.sendMessage({ kind: 'nabu/start', tabId: tab.id });
              return reply.ok ? null : reply.error;
            }
            """,
            AppOrigin);
        started.Should().BeNull();
        await Assertions.Expect(popup.Locator("#state")).ToHaveTextAsync("Recording");

        // Acceptance 6: a flow that starts with a login form. The sign-in click loads the next page. Actions are
        // paced like a person's (see HumanPauseAsync), so each step gets a screenshot of its own moment.
        await HumanPauseAsync();
        await app.GetByLabel("Email").FillAsync("ada@expenses.test");
        await app.Keyboard.PressAsync("Tab");
        await HumanPauseAsync();
        await app.GetByLabel("Password", new() { Exact = true }).FillAsync(Secret);
        await HumanPauseAsync();
        await app.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
        await WaitForAppPageAsync(app, "/expenses", "Expenses");
        await HumanPauseAsync();

        // CAP-02 to CAP-06 with real input: a click that changes the route, typing committed with Tab, a select
        // changed from the keyboard, a checkbox, a second password and a text area. Captured so far: the start page,
        // the email, the password (masked), the sign-in click and the page load it caused; then the click, the
        // route change it caused, the merchant, the category, the checkbox click and its change, the approval
        // password (masked), the notes and the click on the heading.
        await app.GetByRole(AriaRole.Button, new() { Name = "New expense" }).ClickAsync();
        await HumanPauseAsync();
        await app.GetByLabel("Merchant").FillAsync("Coffee shop");
        await app.Keyboard.PressAsync("Tab");
        await HumanPauseAsync();
        await app.Keyboard.PressAsync("ArrowDown");
        await Assertions.Expect(app.GetByLabel("Category")).ToHaveValueAsync("Travel");
        await HumanPauseAsync();
        await app.GetByLabel("Billable").CheckAsync();
        await HumanPauseAsync();
        await app.GetByLabel("Approval password").FillAsync(Secret + "-approval");
        await app.Keyboard.PressAsync("Tab");
        await HumanPauseAsync();
        await app.GetByLabel("Notes").FillAsync("Team breakfast");
        await app.Keyboard.PressAsync("Tab");
        await HumanPauseAsync();
        await app.GetByRole(AriaRole.Heading, new() { Name = "New expense" }).ClickAsync();
        await WaitForStepsAsync(popup, 14);

        // CAP-17: delete the last step (the click on the heading).
        await popup.Locator("#delete-last").ClickAsync();
        await WaitForStepsAsync(popup, 13);
        await Assertions.Expect(popup.Locator("#last")).ToHaveTextAsync("Type in “Notes”");

        // Saving loads a new page: the click and the navigation it caused.
        await app.BringToFrontAsync();
        await HumanPauseAsync();
        await app.GetByRole(AriaRole.Button, new() { Name = "Save expense" }).ClickAsync();
        await WaitForAppPageAsync(app, "/expenses/saved", "Expense saved");
        await WaitForStepsAsync(popup, 15);

        // Never stored on this computer, even while recording.
        var local = await ExtensionStorageAsync(popup);
        local.Should().NotContain(Secret);
        local.Should().Contain("Coffee shop", "the check must be looking at the recorded events");

        // CAP-08: stop, upload, and the guide's editor opens in a new tab.
        var editorOpened = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.Contains("/guides/", StringComparison.Ordinal), Timeout = 60_000 });
        await popup.Locator("#stop").ClickAsync();
        var editor = await editorOpened;
        editor.Url.Should().StartWith(server.BaseUrl + "/guides/").And.EndWith("/edit");
        var guideId = Guid.Parse(editor.Url.Split('/')[^2]);

        // The local copy is deleted once the server has the guide.
        (await ExtensionStorageAsync(popup)).Should().NotContain("Coffee shop");

        // GEN-01 to GEN-04: one readable step per action, from templates: the noise (page loads and route changes a
        // click caused, the click before a checkbox change) is merged away. PRV-06: the email address typed is masked in
        // the step's text, as the workspace's detectors find email addresses by default.
        var steps = await StepsAsync(guideId);
        steps.Select(s => s.Split(" | ")[0]).Should().Equal(
            "Go to Expenses sign-in",
            "Type \"••••••\" into Email",
            "Enter your password in Password",
            "Click the Sign in button",
            "Click the New expense button",
            "Type \"Coffee shop\" into Merchant",
            "Select Travel from Category",
            "Check Billable",
            "Enter your password in Approval password",
            "Type \"Team breakfast\" into Notes",
            "Click the Save expense button");
        (await GuideTitleAsync(guideId)).Should().NotBeNullOrWhiteSpace();

        // GEN-06: the recording went from the sign-in page into the app, so each has a heading; the app's starts with
        // the click that opened the form (its route change kept the page title, so the form is in the same section).
        (await HeadingsAsync(guideId)).Should().Equal(("Expenses sign-in", 0), ("Expenses", 4));

        // CAP-02 and CAP-07: clicks and committed input have a screenshot, with the target highlighted from the
        // element's box the extension measured. Navigations a click caused need no screenshot of their own.
        steps.Where(s => s.StartsWith("Click", StringComparison.Ordinal) || s.StartsWith("Type", StringComparison.Ordinal))
            .Should().HaveCount(6).And.OnlyContain(s => s.EndsWith("| image | highlight", StringComparison.Ordinal));
        steps[0].Should().EndWith("| image | no highlight", "the first step shows where the process starts");

        // PRV-01: every screenshot shows the recorded tab, never another one (here the extension's own page, which
        // is open in a second tab of the same window and was in front a moment before recording started).
        var screenshots = await ScreenshotsAsync(guideId);
        screenshots.OfType<Screenshot>().Should().HaveCountGreaterThanOrEqualTo(7)
            .And.OnlyContain(s => s.CornerColour == ExpensesBackground, "each screenshot is of the expenses app");

        // A click just after a page load gets a screenshot of the new page, not one shared from before the load.
        screenshots[4]!.Hash.Should().NotBe(screenshots[3]!.Hash, "'New expense' is clicked on the page the sign-in loaded");

        // PRV-01: the password appears nowhere.
        server.Requests.Requests.Should().Contain(r => r.Path.Contains("/api/v1/recordings/", StringComparison.Ordinal), "the upload went through the recorder");
        server.Requests.Requests.Where(r => r.Body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Secret)) >= 0).Select(r => r.Path).Should().BeEmpty();
        (await ColumnsContainingAsync(Secret)).Should().BeEmpty();
        FilesContaining(Secret).Should().BeEmpty();
        server.Logs.AllText.Should().NotContain(Secret);
        _browser.ConsoleErrors.Where(e => e.StartsWith("chrome-extension://", StringComparison.Ordinal)).Should().BeEmpty();

        // PRV-01 (acceptance criterion 6): nor in any export of the guide, nor in the exported files the server keeps.
        foreach (var format in new[] { "Pdf", "Markdown", "Native" })
        {
            var text = await ExportedTextAsync(editor, server, guideId, format);
            text.Should().Contain("Enter your password in").And.NotContain(Secret, format);
        }

        FilesContaining(Secret).Should().BeEmpty();
        server.Logs.AllText.Should().NotContain(Secret);

        // LIB-02 (acceptance criterion 8) and SHR-03: a word that is only in one step's text finds the guide, which
        // reads cleanly in the viewer, on a desktop and on a phone.
        await FindAndReadAsync(editor, server, guideId, steps);
    }

    /// <summary>
    /// CAP-11, CAP-12, CAP-13 and CAP-26 end to end: a 3-2-1 countdown that Esc cancels, the recording indicator in the
    /// page, a keyboard shortcut, a move to another tab that was already open and back, and a screenshot taken on
    /// request. Every screenshot shows the tab the person was in, and neither the countdown nor the indicator is in any of
    /// them, though the indicator is on screen the whole time.
    /// </summary>
    [Fact]
    public async Task Follows_the_person_across_tabs_records_a_shortcut_and_keeps_the_indicator_out_of_every_screenshot()
    {
        await ExtensionFlows.ConnectAsync(_browser, fixture.Server, TestAccount.Owner);
        var reports = await _browser.Context.NewPageAsync();
        await reports.GotoAsync($"{ReportsOrigin}/q4");
        var app = await _browser.Context.NewPageAsync();
        await app.GotoAsync($"{AppOrigin}/expenses");
        var popup = await _browser.Context.NewPageAsync();
        await popup.GotoAsync(_browser.ExtensionUrl("popup/popup.html"));
        await Assertions.Expect(popup.Locator("#start")).ToBeVisibleAsync();

        // CAP-13: the countdown is shown in the page and Esc cancels it: nothing is recorded.
        await app.BringToFrontAsync();
        (await StartAsync(popup, countdown: true)).Should().BeNull();
        await Assertions.Expect(app.Locator("nabu-recorder-overlay")).ToHaveCountAsync(1);
        await app.Keyboard.PressAsync("Escape");
        await Assertions.Expect(app.Locator("nabu-recorder-overlay")).ToHaveCountAsync(0);
        await Assertions.Expect(popup.Locator("#start")).ToBeVisibleAsync();
        (await app.EvaluateAsync<string>("() => document.getElementById('status').textContent")).Should().BeEmpty("the page never saw the Esc");

        // Recording starts when the countdown ends.
        await app.BringToFrontAsync();
        (await StartAsync(popup, countdown: true)).Should().BeNull();
        await Assertions.Expect(popup.Locator("#state")).ToHaveTextAsync("Recording", new() { Timeout = 15_000 });
        await WaitForStepsAsync(popup, 1);

        // The indicator is on screen: a dark pill in the bottom right corner of the page.
        await HumanPauseAsync();
        IndicatorArea(await app.ScreenshotAsync()).Should().Contain(DarkPixel, "the recording indicator shows while recording");

        await app.GetByRole(AriaRole.Button, new() { Name = "New expense" }).ClickAsync();
        await HumanPauseAsync();

        // CAP-26: a shortcut the page handles itself.
        await app.Keyboard.PressAsync("Control+s");
        await Assertions.Expect(app.Locator("#status")).ToHaveTextAsync("Draft saved");
        await HumanPauseAsync();

        // CAP-11: to a tab that was already open, where the person clicks; then back.
        await reports.BringToFrontAsync();
        await HumanPauseAsync();
        await reports.GetByRole(AriaRole.Button, new() { Name = "Export" }).ClickAsync();
        await HumanPauseAsync();
        await app.BringToFrontAsync();
        await HumanPauseAsync();

        // CAP-12: a screenshot step taken on request (the popup's button, as the hotkey does).
        (await popup.EvaluateAsync<string?>("async () => { const r = await chrome.runtime.sendMessage({ kind: 'nabu/screenshot' }); return r.ok ? null : r.error; }")).Should().BeNull();
        await WaitForStepsAsync(popup, 8);

        var editorOpened = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.Contains("/guides/", StringComparison.Ordinal), Timeout = 60_000 });
        await popup.Locator("#stop").ClickAsync();
        var editor = await editorOpened;
        var guideId = Guid.Parse(editor.Url.Split('/')[^2]);

        var steps = await StepsAsync(guideId);
        steps.Select(s => s.Split(" | ")[0]).Should().Equal(
            "Go to Expenses",
            "Click the New expense button",
            "Press Ctrl+S",
            "Switch to tab: Q4 report",
            "Click the Export button",
            "Switch to tab: Expenses",
            "Look at Expenses");

        // Every screenshot is of the tab the step happened in, and none shows the countdown or the indicator.
        var screenshots = await ScreenshotsAsync(guideId);
        screenshots.Should().HaveCount(7).And.OnlyContain(s => s != null);
        screenshots.Select(s => s!.CornerColour).Should().Equal(
            ExpensesBackground, ExpensesBackground, ExpensesBackground, ReportsBackground, ReportsBackground, ExpensesBackground, ExpensesBackground);
        screenshots.Should().OnlyContain(s => s!.IndicatorAreaClear, "the indicator is hidden before every screenshot (CAP-13)");
        _browser.ConsoleErrors.Where(e => e.StartsWith("chrome-extension://", StringComparison.Ordinal)).Should().BeEmpty();
    }

    /// <summary>Starts recording the expenses app from the popup page, as the toolbar popup does; returns the error, if any.</summary>
    private static Task<string?> StartAsync(IPage popup, bool countdown) => popup.EvaluateAsync<string?>(
        """
        async ([origin, countdown]) => {
          const [tab] = await chrome.tabs.query({ url: origin + '/*' });
          const reply = await chrome.runtime.sendMessage({ kind: 'nabu/start', tabId: tab.id, countdown });
          return reply.ok ? null : reply.error;
        }
        """,
        new object[] { AppOrigin, countdown });

    /// <summary>The colour of the recording indicator (CAP-13): Bootstrap's dark grey.</summary>
    private static readonly SkiaSharp.SKColor DarkPixel = new(0x21, 0x25, 0x29);

    /// <summary>The pixels of the bottom right corner of a screenshot, where the recording indicator is drawn.</summary>
    private static List<SkiaSharp.SKColor> IndicatorArea(byte[] png)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(png);
        return IndicatorArea(bitmap);
    }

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

    /// <summary>The test server's certificate is one the browser is told to trust; requests made outside a page are told the same.</summary>
    private static readonly APIRequestContextOptions Trusting = new() { IgnoreHTTPSErrors = true };

    /// <summary>Exports the guide with the page's sign-in, as the Export menu does, and returns everything readable in the file.</summary>
    /// <summary>
    /// v0.5 acceptance criterion 10 (CAP-09, NFR-06, ADR 0045): the network goes away halfway through an upload and comes
    /// back. The extension keeps the recording, tries again by itself, and the guide has every step once.
    /// </summary>
    [Fact]
    public async Task A_recording_survives_the_network_going_away_halfway_through_its_upload()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);
        var app = await _browser.Context.NewPageAsync();
        await app.GotoAsync($"{AppOrigin}/expenses");
        var popup = await ExtensionFlows.StartRecordingAsync(_browser, app);
        await HumanPauseAsync();
        await app.GetByRole(AriaRole.Button, new() { Name = "New expense" }).ClickAsync();
        await HumanPauseAsync();
        await app.GetByLabel("Merchant").FillAsync("Taxi");
        await app.Keyboard.PressAsync("Tab");
        await HumanPauseAsync();
        await app.GetByLabel("Billable").CheckAsync();
        await HumanPauseAsync();
        await app.GetByLabel("Notes").FillAsync("Airport");
        await app.Keyboard.PressAsync("Tab");
        await HumanPauseAsync();
        var recorded = int.Parse((await popup.Locator("#steps").TextContentAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        recorded.Should().BeGreaterThan(4);

        // The network goes away once two steps have reached the server: every request for the rest is cut.
        var stepsSent = 0;
        server.Requests.Drop = context =>
            HttpMethods.IsPut(context.Request.Method)
            && context.Request.Path.StartsWithSegments("/api/v1/recordings")
            && context.Request.Path.Value!.Contains("/steps/", StringComparison.Ordinal)
            && Interlocked.Increment(ref stepsSent) > 2;
        try
        {
            var editorOpened = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.Contains("/guides/", StringComparison.Ordinal), Timeout = 120_000 });
            await popup.Locator("#stop").ClickAsync();

            // The extension tries a few times, then keeps the recording and waits to try again by itself.
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (server.Requests.Dropped < 4)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the upload should have been tried while the network was away");
                await Task.Delay(250, TestContext.Current.CancellationToken);
            }

            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            editorOpened.IsCompleted.Should().BeFalse("the recording cannot complete while its steps cannot be sent");

            // CAP-09: the popup lists the recording under "Pending uploads": its page, its steps, why it is waiting and
            // when it tries again, with Retry now and Discard.
            var waiting = await _browser.Context.NewPageAsync();
            await waiting.GotoAsync(_browser.ExtensionUrl("popup/popup.html"));
            await Assertions.Expect(waiting.Locator("#uploads")).ToBeVisibleAsync();
            await Assertions.Expect(waiting.Locator("#uploads-heading")).ToHaveTextAsync("Pending uploads");
            var pending = waiting.Locator("#upload-list > li");
            await Assertions.Expect(pending).ToHaveCountAsync(1);
            await Assertions.Expect(pending).ToContainTextAsync("Expenses");
            await Assertions.Expect(pending).ToContainTextAsync($"{recorded} steps");
            await Assertions.Expect(pending.Filter(new()
            {
                HasText = "The Nabu server could not be reached. Check your connection. Trying again at",
                Has = waiting.GetByRole(AriaRole.Button, new() { Name = "Retry now" }),
            })).ToBeVisibleAsync(new() { Timeout = 45_000 });
            await Assertions.Expect(pending.GetByRole(AriaRole.Button, new() { Name = "Discard" })).ToBeVisibleAsync();

            // The network comes back: the next attempt, by itself, completes the recording.
            server.Requests.Drop = null;
            var editor = await editorOpened;
            var guideId = Guid.Parse(editor.Url.Split('/')[^2]);

            // Once the server has the guide, nothing waits on this computer any more.
            await Assertions.Expect(pending).ToHaveCountAsync(0);
            await Assertions.Expect(waiting.Locator("#uploads")).ToBeHiddenAsync();

            // The recording's events are gone once the guide is made; the guide shows every step once, in order.
            var steps = await StepsAsync(guideId);
            steps.Should().Equal(
                "Go to Expenses |  | image | no highlight",
                "Click the New expense button |  | image | highlight",
                "Type \"Taxi\" into Merchant | Taxi | image | highlight",
                "Check Billable |  | image | highlight",
                "Type \"Airport\" into Notes | Airport | image | highlight");
        }
        finally
        {
            server.Requests.Drop = null;
        }

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// CAP-09: the "Pending uploads" list's buttons. While the network is away, Retry now tries again at once rather than
    /// at the time it shows, and Discard (once confirmed) deletes the recording from this computer: the list empties and
    /// nothing is uploaded when the network comes back.
    /// </summary>
    [Fact]
    public async Task Retry_now_and_discard_act_on_a_recording_waiting_to_upload()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);
        var app = await _browser.Context.NewPageAsync();
        await app.GotoAsync($"{AppOrigin}/expenses");
        var popup = await ExtensionFlows.StartRecordingAsync(_browser, app);
        await HumanPauseAsync();
        await app.GetByRole(AriaRole.Button, new() { Name = "New expense" }).ClickAsync();
        await Assertions.Expect(popup.Locator("#steps")).Not.ToHaveTextAsync("1", new() { Timeout = 15_000 });
        await HumanPauseAsync();

        // No step reaches the server.
        server.Requests.Drop = context =>
            HttpMethods.IsPut(context.Request.Method)
            && context.Request.Path.StartsWithSegments("/api/v1/recordings")
            && context.Request.Path.Value!.Contains("/steps/", StringComparison.Ordinal);
        try
        {
            await popup.Locator("#stop").ClickAsync();
            var pending = popup.Locator("#upload-list > li");
            var retry = pending.GetByRole(AriaRole.Button, new() { Name = "Retry now" });
            await Assertions.Expect(pending.Filter(new()
            {
                HasText = "Trying again at",
                Has = popup.GetByRole(AriaRole.Button, new() { Name = "Retry now" }),
            })).ToBeVisibleAsync(new() { Timeout = 30_000 });

            // Retry now: the next attempt starts at once, not half a minute later.
            var dropped = server.Requests.Dropped;
            await retry.ClickAsync();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (server.Requests.Dropped <= dropped)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "Retry now should try to upload at once");
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            // Discard asks first, then deletes the recording here, even while an attempt is running.
            string? question = null;
            popup.Dialog += async (_, dialog) =>
            {
                question = dialog.Message;
                await dialog.AcceptAsync();
            };
            await pending.GetByRole(AriaRole.Button, new() { Name = "Discard" }).ClickAsync();
            await Assertions.Expect(pending).ToHaveCountAsync(0);
            await Assertions.Expect(popup.Locator("#uploads")).ToBeHiddenAsync();
            question.Should().StartWith("Discard this recording?");

            // Nothing is left to upload when the network comes back.
            server.Requests.Drop = null;
            (await popup.EvaluateAsync<string?>("async () => { const r = await chrome.runtime.sendMessage({ kind: 'nabu/retry-upload' }); return r.ok ? null : r.error; }"))
                .Should().Be("There is no upload to retry.");
            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            _browser.Context.Pages.Should().NotContain(p => p.Url.Contains("/guides/", StringComparison.Ordinal), "a discarded recording never becomes a guide");
            await Assertions.Expect(pending).ToHaveCountAsync(0);
            (await ExtensionStorageAsync(popup)).Should().NotContain("New expense", "the discarded recording's steps are gone from this computer");
        }
        finally
        {
            server.Requests.Drop = null;
        }

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    private static async Task<string> ExportedTextAsync(IPage page, NabuServer server, Guid guideId, string format)
    {
        var token = await page.EvaluateAsync<string>("() => document.querySelector('meta[name=\"request-verification-token\"]').content");
        var api = page.Context.APIRequest;
        var started = await api.PostAsync(
            $"{server.BaseUrl}/api/v1/guides/{guideId}/exports",
            new() { DataObject = new { format }, Headers = new Dictionary<string, string> { ["RequestVerificationToken"] = token }, IgnoreHTTPSErrors = true });
        started.Status.Should().Be(202, await started.TextAsync());
        var status = (await started.JsonAsync())!.Value;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (status.GetProperty("status").GetString() is "Queued" or "Running")
        {
            DateTime.UtcNow.Should().BeBefore(deadline, $"the {format} export should finish");
            await Task.Delay(250, TestContext.Current.CancellationToken);
            status = (await (await api.GetAsync($"{server.BaseUrl}/api/v1/guides/{guideId}/exports/{status.GetProperty("id").GetString()}", Trusting)).JsonAsync())!.Value;
        }

        status.GetProperty("status").GetString().Should().Be("Succeeded");
        var file = await (await api.GetAsync(server.BaseUrl + status.GetProperty("downloadUrl").GetString(), Trusting)).BodyAsync();
        var raw = Encoding.Latin1.GetString(file);
        if (format == "Pdf")
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(file);
            return raw + "\n" + string.Join(' ', pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        }

        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(file), System.IO.Compression.ZipArchiveMode.Read);
        var text = new StringBuilder(raw);
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            text.Append('\n').Append(entry.FullName).Append('\n').Append(await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }

        return text.ToString();
    }

    private async Task FindAndReadAsync(IPage page, NabuServer server, Guid guideId, List<string> steps)
    {
        var errorsBefore = _browser.ConsoleErrors.Count;
        await page.GotoAsync(server.BaseUrl + "/");
        await page.Locator("#library-q").PressSequentiallyAsync("breakf");
        await Assertions.Expect(page.Locator("#library-count")).ToContainTextAsync("matching “breakf”");
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/w/[a-z0-9-]+\\?q=breakf$"), new() { Timeout = 20_000 });

        // The full-text index takes a moment to include a new guide.
        var card = page.Locator($"[data-guide-id='{guideId}']");
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (await card.CountAsync() == 0)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the new guide should be found by a word from one of its steps");
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await page.ReloadAsync();
        }

        await Assertions.Expect(page.Locator("#guide-list > li")).ToHaveCountAsync(1);
        await Browser.CaptureAsync(page, "library-search");
        await card.GetByRole(AriaRole.Link).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync($"{server.BaseUrl}/guides/{guideId}", new() { Timeout = 20_000 });

        var items = page.Locator("ol.guide-steps > li");
        await Assertions.Expect(items).ToHaveCountAsync(steps.Count);
        await Assertions.Expect(page.Locator("#step-10 .step-text")).ToHaveTextAsync(steps[9].Split(" | ")[0]);
        await Assertions.Expect(page.Locator("h2.guide-section")).ToHaveTextAsync(["Expenses sign-in", "Expenses"]);

        // Every screenshot loads (lazily, through the access-checked address) once it is scrolled into view.
        var images = page.Locator("img.step-image");
        (await images.CountAsync()).Should().BeGreaterThanOrEqualTo(6);
        for (var i = 0; i < await images.CountAsync(); i++)
        {
            var image = images.Nth(i);
            await image.ScrollIntoViewIfNeededAsync();
            await Assertions.Expect(image).ToHaveJSPropertyAsync("complete", true);
            (await image.EvaluateAsync<int>("img => img.naturalWidth")).Should().BeGreaterThan(0, $"image {i + 1} should load");
        }

        await Browser.CaptureAsync(page, "viewer");

        // Mobile-friendly: nothing is wider than a phone screen.
        await page.SetViewportSizeAsync(390, 844);
        await page.ReloadAsync();
        (await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth")).Should().BeTrue("the viewer fits a phone screen");
        await images.First.ScrollIntoViewIfNeededAsync();
        (await images.First.BoundingBoxAsync())!.Width.Should().BeLessThanOrEqualTo(390);
        await Browser.CaptureAsync(page, "viewer-phone");

        _browser.ConsoleErrors.Skip(errorsBefore).Should().BeEmpty();
    }

    /// <summary>
    /// chrome.identity.launchWebAuthFlow opens the server's authorize page in its own window. Playwright sees it as a
    /// page when the browser shows it in a tab; when it completes without showing anything (already signed in), the
    /// options page simply reports success.
    /// </summary>
    private async Task SignInThroughServerAsync(IPage options, TestAccount account)
    {
        var authWindow = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.StartsWith(fixture.Server.BaseUrl, StringComparison.Ordinal), Timeout = 10_000 });
        await options.Locator("#sign-in").ClickAsync();
        var signedIn = options.Locator("#signed-in");
        try
        {
            var page = await authWindow;
            if (page.Url.Contains("/Account/Login", StringComparison.Ordinal))
            {
                await WebFlows.SignInAsync(page, account);
            }
        }
        catch (TimeoutException)
        {
            // No window to fill in: the flow completed with the existing session.
        }

        await Assertions.Expect(signedIn).ToBeVisibleAsync(new() { Timeout = 30_000 });
    }

    private static async Task WaitForStepsAsync(IPage popup, int count) =>
        await Assertions.Expect(popup.Locator("#steps")).ToHaveTextAsync(count.ToString(System.Globalization.CultureInfo.InvariantCulture), new() { Timeout = 15_000 });

    /// <summary>
    /// Everything the extension keeps: chrome.storage (local and session) and the recordings in IndexedDB. Read from
    /// an extension page, which shares its storage with the service worker.
    /// </summary>
    private static async Task<string> ExtensionStorageAsync(IPage extensionPage)
    {
        return await extensionPage.EvaluateAsync<string>(
            """
            async () => {
              const read = (store) => new Promise((resolve, reject) => {
                const open = indexedDB.open('nabu');
                open.onerror = () => reject(open.error);
                open.onsuccess = () => {
                  const db = open.result;
                  const request = db.transaction(store).objectStore(store).getAll();
                  request.onsuccess = () => { db.close(); resolve(request.result); };
                  request.onerror = () => reject(request.error);
                };
              });
              const events = await read('events');
              const recordings = await read('recordings');
              const bytes = events.filter((e) => e.image).map((e) => new TextDecoder('latin1').decode(e.image.bytes)).join('');
              return JSON.stringify({
                local: await chrome.storage.local.get(null),
                session: await chrome.storage.session.get(null),
                recordings,
                events: events.map((e) => ({ ...e, image: undefined })),
              }) + bytes;
            }
            """);
    }

    private async Task<List<string>> StepsAsync(Guid guideId)
    {
        await using var connection = new SqlConnection(fixture.Server.Services.DatabaseConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand("SELECT InstructionText + ' | ' + ISNULL(TypedValue, '') + ' | ' + IIF(ImageBlobKey IS NULL, 'no image', 'image') + ' | ' + IIF(TRY_CAST(JSON_VALUE(ViewJson, '$.highlight.width') AS int) > 0, 'highlight', 'no highlight') FROM Steps WHERE GuideId = @id AND Kind = 0 ORDER BY SortOrder", connection);
        command.Parameters.AddWithValue("@id", guideId);
        var steps = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            steps.Add(reader.GetString(0));
        }

        return steps;
    }

    /// <summary>GEN-06: each section heading of the guide, with the number of steps before it.</summary>
    private async Task<List<(string Title, int StepsBefore)>> HeadingsAsync(Guid guideId)
    {
        await using var connection = new SqlConnection(fixture.Server.Services.DatabaseConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand(
            "SELECT s.InstructionText, (SELECT COUNT(*) FROM Steps p WHERE p.GuideId = s.GuideId AND p.Kind = 0 AND p.SortOrder < s.SortOrder) FROM Steps s WHERE s.GuideId = @id AND s.Kind = 1 ORDER BY s.SortOrder",
            connection);
        command.Parameters.AddWithValue("@id", guideId);
        var headings = new List<(string, int)>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            headings.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return headings;
    }

    private async Task<string?> GuideTitleAsync(Guid guideId)
    {
        await using var connection = new SqlConnection(fixture.Server.Services.DatabaseConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand("SELECT Title FROM Guides WHERE Id = @id", connection);
        command.Parameters.AddWithValue("@id", guideId);
        return (string?)await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Every text column of every table that contains <paramref name="needle"/>.</summary>
    private async Task<List<string>> ColumnsContainingAsync(string needle)
    {
        await using var connection = new SqlConnection(fixture.Server.Services.DatabaseConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var columns = new List<(string Schema, string Table, string Column)>();
        await using (var list = new SqlCommand(
            """
            SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME
            FROM INFORMATION_SCHEMA.COLUMNS c
            JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
            WHERE t.TABLE_TYPE = 'BASE TABLE' AND c.DATA_TYPE IN ('nvarchar', 'varchar', 'nchar', 'char', 'ntext', 'text')
            """,
            connection))
        await using (var reader = await list.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        columns.Should().Contain(c => c.Table == "Steps" && c.Column == "TypedValue");
        var hits = new List<string>();
        foreach (var (schema, table, column) in columns)
        {
            await using var search = new SqlCommand($"SELECT COUNT(*) FROM [{schema}].[{table}] WHERE CAST([{column}] AS nvarchar(max)) LIKE @needle", connection);
            search.Parameters.AddWithValue("@needle", $"%{needle}%");
            if ((int)(await search.ExecuteScalarAsync(TestContext.Current.CancellationToken))! > 0)
            {
                hits.Add($"{table}.{column}");
            }
        }

        return hits;
    }

    /// <summary>The background colour of the recorded app (see <see cref="ExpensesApp"/>).</summary>
    private const string ExpensesBackground = "#fdf1d6";

    /// <summary>The background colour of the second app, open in another tab (see <see cref="ReportsApp"/>).</summary>
    private const string ReportsBackground = "#d6e8fd";

    /// <summary>
    /// A person takes the better part of a second between actions; Playwright takes milliseconds. Chrome allows
    /// about two screenshots a second, and actions closer together than 300 ms share one by design, so a test at
    /// machine speed would mostly test that sharing.
    /// </summary>
    /// <summary>
    /// Waits for the app to load <paramref name="path"/> and show its heading. The test needs the new page, not a load
    /// event: when the page has already arrived, <c>WaitForURLAsync</c> (even with <c>Commit</c>) goes on to wait for
    /// a load state and timed out now and then in CI, so the URL is asserted by polling instead.
    /// </summary>
    private static async Task WaitForAppPageAsync(IPage app, string path, string heading)
    {
        await Assertions.Expect(app).ToHaveURLAsync($"{AppOrigin}{path}", new() { Timeout = 20_000 });
        await Assertions.Expect(app.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })).ToBeVisibleAsync();
    }

    private static Task HumanPauseAsync() => Task.Delay(700, TestContext.Current.CancellationToken);

    /// <summary>
    /// A stored original screenshot: the colour of its top-left pixel, a hash of its pixels, and whether the bottom right
    /// corner, where the recording indicator is drawn, shows nothing but the page's background.
    /// </summary>
    private sealed record Screenshot(string CornerColour, string Hash, bool IndicatorAreaClear);

    /// <summary>The original screenshot of each step of the guide, in order (null for a step without one).</summary>
    private async Task<List<Screenshot?>> ScreenshotsAsync(Guid guideId)
    {
        var keys = new List<string?>();
        await using (var connection = new SqlConnection(fixture.Server.Services.DatabaseConnectionString()))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new SqlCommand("SELECT ImageBlobKey FROM Steps WHERE GuideId = @id AND Kind = 0 ORDER BY SortOrder", connection);
            command.Parameters.AddWithValue("@id", guideId);
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                keys.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
            }
        }

        var blobs = fixture.Server.Services.GetRequiredService<Nabu.Core.Storage.IBlobStore>();
        var screenshots = new List<Screenshot?>();
        foreach (var key in keys)
        {
            if (key is null)
            {
                screenshots.Add(null);
                continue;
            }

            await using var stream = await blobs.OpenReadAsync(key, TestContext.Current.CancellationToken);
            stream.Should().NotBeNull(key);
            using var bitmap = SkiaSharp.SKBitmap.Decode(stream!);
            var pixel = bitmap.GetPixel(1, 1);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bitmap.Bytes));
            screenshots.Add(new Screenshot($"#{pixel.Red:x2}{pixel.Green:x2}{pixel.Blue:x2}", hash, IndicatorArea(bitmap).All(p => p == pixel)));
        }

        return screenshots;
    }

    private List<string> FilesContaining(string needle)
    {
        var bytes = Encoding.UTF8.GetBytes(needle);
        var root = fixture.Server.BlobRoot;
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Should().NotBeEmpty("the guide's screenshots are stored");
        return [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => File.ReadAllBytes(f).AsSpan().IndexOf(bytes) >= 0)];
    }

    /// <summary>
    /// A small expenses app: a sign-in page whose button loads the app, a button that shows a form (a route change
    /// without a page load), and a save that loads a new page. Served by Playwright for every path on the site.
    /// </summary>
    private const string ExpensesApp =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Expenses</title><style>html { background: #fdf1d6; }</style></head>
        <body>
          <main>
            <p id="status" role="status"></p>
            <section id="login" hidden>
              <h1>Sign in</h1>
              <form id="login-form">
                <p><label for="email">Email</label> <input type="email" id="email" name="email" autocomplete="username"></p>
                <p><label for="password">Password</label> <input type="password" id="password" name="password" autocomplete="current-password"></p>
                <button type="submit">Sign in</button>
              </form>
            </section>
            <section id="expenses" hidden>
              <h1>Expenses</h1>
              <button type="button" id="new-expense">New expense</button>
              <form id="form" hidden>
                <h2>New expense</h2>
                <p><label for="merchant">Merchant</label> <input id="merchant" name="merchant"></p>
                <p><label for="category">Category</label>
                  <select id="category" name="category"><option>Meals</option><option>Travel</option></select></p>
                <p><input type="checkbox" id="billable" name="billable"> <label for="billable">Billable</label></p>
                <p><label for="approval">Approval password</label> <input type="password" id="approval" name="approval" autocomplete="current-password"></p>
                <p><label for="notes">Notes</label> <textarea id="notes" name="notes"></textarea></p>
                <button type="submit" id="save">Save expense</button>
              </form>
            </section>
            <section id="saved" hidden><h1>Expense saved</h1></section>
          </main>
          <script>
            const page = { '/login': 'login', '/expenses/saved': 'saved' }[location.pathname] || 'expenses';
            document.getElementById(page).hidden = false;
            document.title = { login: 'Expenses sign-in', saved: 'Expense saved', expenses: 'Expenses' }[page];
            document.getElementById('login-form').addEventListener('submit', (event) => {
              event.preventDefault();
              location.href = '/expenses';
            });
            document.getElementById('new-expense').addEventListener('click', () => {
              document.getElementById('form').hidden = false;
              history.pushState({}, '', '/expenses/new');
            });
            document.getElementById('form').addEventListener('submit', (event) => {
              event.preventDefault();
              location.href = '/expenses/saved';
            });
            // CAP-26: the app's own shortcut; Esc is noted, to show the page never sees the one that cancels a countdown.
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
    private const string ReportsApp =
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
}

internal static class ServiceProviderExtensions
{
    public static string DatabaseConnectionString(this IServiceProvider services) =>
        services.GetRequiredService<IConfiguration>().GetConnectionString("Default")!;
}
