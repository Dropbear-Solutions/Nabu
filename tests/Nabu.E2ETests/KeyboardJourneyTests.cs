using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// A11Y-02 (ADR 0067): the whole journey with the keyboard alone, with the real extension: record a process on a web
/// page, stop, edit the guide the extension opens, and share it with a link that someone else then reads.
/// </summary>
/// <remarks>
/// One step is not a key press. Recording starts with the extension's shortcut, Alt+Shift+R (CAP-12), which the browser
/// itself handles: Playwright's key presses go to the page, never to the browser's own shortcuts, and the toolbar
/// button cannot be reached from a test. So the test sends the message the shortcut's handler sends (start the tab in
/// front, with the countdown), from an extension page. Everything else, in the recorded page, in the extension's popup,
/// in the editor, in the share dialog and in the shared guide, is done with Tab, Enter, the arrow keys and typing; the
/// mouse is never used. Connecting the extension and creating the account come before the journey and are shared with
/// the other tests (ExtensionFlows.ConnectAsync).
/// </remarks>
public sealed class KeyboardJourneyTests(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string DesksOrigin = "https://desks.e2e.test";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{DesksOrigin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = DesksPage }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Records_edits_and_shares_a_guide_with_the_keyboard_alone()
    {
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);
        var desks = await _browser.Context.NewPageAsync();
        await desks.GotoAsync($"{DesksOrigin}/book");
        var popup = await _browser.Context.NewPageAsync();
        await popup.GotoAsync(_browser.ExtensionUrl("popup/popup.html"));
        await Assertions.Expect(popup.Locator("#start")).ToBeVisibleAsync();

        // Alt+Shift+R on the desks page (see the remarks): recording starts after the countdown.
        await desks.BringToFrontAsync();
        (await popup.EvaluateAsync<string?>(
            """
            async (origin) => {
              const [tab] = await chrome.tabs.query({ url: origin + '/*' });
              const reply = await chrome.runtime.sendMessage({ kind: 'nabu/start', tabId: tab.id, countdown: true });
              return reply.ok ? null : reply.error;
            }
            """,
            DesksOrigin)).Should().BeNull();
        await Assertions.Expect(popup.Locator("#state")).ToHaveTextAsync("Recording", new() { Timeout = 15_000 });
        await ExtensionFlows.WaitForStepsAsync(popup, 1);

        // CAP-02 to CAP-05 and CAP-26 from the keyboard: Tab to the field, type a note and move on with Tab, choose a room
        // with the arrow keys, Tab to the button and press it with Enter. Tab outside a text field is a step of its own
        // (ADR 0045), so a keyboard user's guide says how they got from one control to the next.
        await ExtensionFlows.HumanPauseAsync();
        await TabToAsync(desks, "#notes");
        await desks.Keyboard.TypeAsync("Window seat");
        await desks.Keyboard.PressAsync("Tab");
        await Assertions.Expect(desks.Locator("#room")).ToBeFocusedAsync();
        await ExtensionFlows.HumanPauseAsync();
        await desks.Keyboard.PressAsync("ArrowDown");
        await Assertions.Expect(desks.Locator("#room")).ToHaveValueAsync("Library");
        await ExtensionFlows.HumanPauseAsync();
        await TabToAsync(desks, "#book");
        await desks.Keyboard.PressAsync("Enter");
        await Assertions.Expect(desks.Locator("#status")).ToHaveTextAsync("Desk booked");
        await ExtensionFlows.WaitForStepsAsync(popup, 6);

        // Stop in the popup with Tab and Enter: the extension uploads and opens the guide's editor.
        var editorOpened = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.Contains("/guides/", StringComparison.Ordinal), Timeout = 90_000 });
        await TabToAsync(popup, "#stop");
        await popup.Keyboard.PressAsync("Enter");
        var editor = await editorOpened;
        var guideId = Guid.Parse(editor.Url.Split('/')[^2]);
        await Assertions.Expect(editor.Locator(".step-card .ql-editor").Last).ToBeVisibleAsync(new() { Timeout = 15_000 });
        (await Uploads.StepTextsAsync(server, guideId)).Select(s => s.Split(" | ")[0]).Should().Equal(
            "Go to Book a desk",
            "Press Tab",
            "Type \"Window seat\" into Notes",
            "Select Library from Room",
            "Press Tab",
            "Click the Book button");

        // Edit: the last step's text, reached with Tab, changed by typing and saved on leaving it.
        await TabToAsync(editor, ".step-card:last-of-type .ql-editor");
        await editor.Keyboard.PressAsync("Control+End");
        await editor.Keyboard.TypeAsync(" to confirm");
        await editor.Keyboard.PressAsync("Tab");
        await Assertions.Expect(editor.Locator("#save-status")).ToHaveAttributeAsync("data-state", "saved");
        (await Uploads.StepTextsAsync(server, guideId)).Last().Should().StartWith("Click the Book button to confirm");

        // Share: back to the Share button at the top with Shift+Tab, the link's audience with the arrow keys, Create link
        // with Enter.
        await TabToAsync(editor, "#share-guide", backwards: true);
        await editor.Keyboard.PressAsync("Enter");
        var dialog = editor.Locator("#share-dialog");
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await TabToAsync(editor, "#share-link-access");
        await editor.Keyboard.PressAsync("ArrowDown");
        await Assertions.Expect(dialog.Locator("#share-link-access")).ToHaveValueAsync("Anyone");
        await TabToAsync(editor, "#share-link-create");
        await editor.Keyboard.PressAsync("Enter");
        var link = dialog.Locator("#share-link-url");
        await Assertions.Expect(link).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("/s/[A-Za-z0-9_-]{43}$"));
        var url = await link.InputValueAsync();

        // The focus is on the new link's address, not lost with the Create link button, so Esc closes the dialog.
        await Assertions.Expect(link).ToBeFocusedAsync();
        await editor.Keyboard.PressAsync("Escape");
        await Assertions.Expect(dialog).ToBeHiddenAsync();

        // Someone without an account opens the link and goes through the guide by keyboard: the skip link, then the
        // arrow keys, one step at a time, to the step edited above.
        await using var reader = await Browser.LaunchAsync(withExtension: false);
        var shared = await reader.Context.NewPageAsync();
        await shared.GotoAsync(url.Contains('?', StringComparison.Ordinal) ? url + "&mode=steps" : url + "?mode=steps");
        await shared.Keyboard.PressAsync("Tab");
        (await shared.EvaluateAsync<string>("() => document.activeElement ? document.activeElement.textContent : ''")).Should().Contain("Skip to content");
        await shared.Keyboard.PressAsync("Enter");
        var position = shared.Locator(".guide-slideshow-position");
        await Assertions.Expect(position).ToHaveTextAsync("1 of 6");
        for (var i = 2; i <= 6; i++)
        {
            await shared.Keyboard.PressAsync("ArrowRight");
            await Assertions.Expect(position).ToHaveTextAsync($"{i} of 6");
        }

        await Assertions.Expect(shared.GetByText("to confirm")).ToBeVisibleAsync();
        _browser.ConsoleErrors.Should().BeEmpty();
        reader.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// Presses Tab (or Shift+Tab) until the focus is on an element matching <paramref name="selector"/> (at most 150
    /// times).
    /// </summary>
    private static async Task TabToAsync(IPage page, string selector, bool backwards = false)
    {
        for (var i = 0; i < 150; i++)
        {
            if (await page.EvaluateAsync<bool>("s => !!document.activeElement && document.activeElement.matches(s)", selector))
            {
                return;
            }

            await page.Keyboard.PressAsync(backwards ? "Shift+Tab" : "Tab");
        }

        throw new InvalidOperationException($"Tab never reached {selector}.");
    }

    /// <summary>A desk booking form, used with the keyboard only.</summary>
    private const string DesksPage =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Book a desk</title><style>html { background: #e2f0fd; }</style></head>
        <body>
          <main>
            <h1>Book a desk</h1>
            <p><label for="notes">Notes</label> <input id="notes" name="notes" autocomplete="off"></p>
            <p><label for="room">Room</label>
              <select id="room" name="room"><option>Atrium</option><option>Library</option></select></p>
            <button type="button" id="book">Book</button>
            <p id="status" role="status"></p>
          </main>
          <script>
            document.getElementById('book').addEventListener('click', () => {
              document.getElementById('status').textContent = 'Desk booked';
            });
          </script>
        </body>
        </html>
        """;
}
