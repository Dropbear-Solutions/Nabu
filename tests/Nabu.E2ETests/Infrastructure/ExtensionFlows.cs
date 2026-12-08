using Microsoft.Playwright;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>Steps in the browser extension that several tests share.</summary>
internal static class ExtensionFlows
{
    /// <summary>
    /// CAP-25 and SEC-09: adds the server in the extension's options and signs in through the server's own page.
    /// The account is created first, or signed in to if it exists.
    /// </summary>
    public static async Task ConnectAsync(Browser browser, NabuServer server, TestAccount account)
    {
        var web = await browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(web, server, account);
        await web.CloseAsync();

        var options = await browser.Context.NewPageAsync();
        await options.GotoAsync(browser.ExtensionUrl("options/options.html"));
        await options.Locator("#server-url").FillAsync(server.BaseUrl);
        await options.GetByRole(AriaRole.Button, new() { Name = "Add server" }).ClickAsync();
        await Assertions.Expect(options.Locator("#message")).ToContainTextAsync("Connected to");

        // The server's own page signs in (authorization code + PKCE); with a session it completes on its own.
        var authWindow = browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.StartsWith(server.BaseUrl, StringComparison.Ordinal), Timeout = 10_000 });
        await options.Locator("#sign-in").ClickAsync();
        try
        {
            var auth = await authWindow;
            if (auth.Url.Contains("/Account/Login", StringComparison.Ordinal))
            {
                await WebFlows.SignInAsync(auth, account);
            }
        }
        catch (TimeoutException)
        {
            // No window to fill in: the flow completed with the existing session.
        }

        await Assertions.Expect(options.Locator("#signed-in")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await options.CloseAsync();
    }

    /// <summary>CAP-01: starts recording <paramref name="page"/> and returns the popup, which shows the step count.</summary>
    public static async Task<IPage> StartRecordingAsync(Browser browser, IPage page)
    {
        var popup = await browser.Context.NewPageAsync();
        await popup.GotoAsync(browser.ExtensionUrl("popup/popup.html"));
        await Assertions.Expect(popup.Locator("#start")).ToBeVisibleAsync();
        await page.BringToFrontAsync();
        var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
        var started = await popup.EvaluateAsync<string?>(
            """
            async (origin) => {
              const [tab] = await chrome.tabs.query({ url: origin + '/*' });
              const reply = await chrome.runtime.sendMessage({ kind: 'nabu/start', tabId: tab.id });
              return reply.ok ? null : reply.error;
            }
            """,
            origin);
        started.Should().BeNull();
        await Assertions.Expect(popup.Locator("#state")).ToHaveTextAsync("Recording");
        await page.BringToFrontAsync();
        return popup;
    }

    /// <summary>Throws the recording away, as the popup's Discard button does.</summary>
    public static Task DiscardAsync(IPage popup) =>
        popup.EvaluateAsync("() => chrome.runtime.sendMessage({ kind: 'nabu/discard' })");

    /// <summary>Starts recording the tab showing <paramref name="origin"/> from an extension page; returns the error, if any.</summary>
    public static Task<string?> TryStartAsync(IPage extensionPage, string origin) => extensionPage.EvaluateAsync<string?>(
        """
        async (origin) => {
          const [tab] = await chrome.tabs.query({ url: origin + '/*' });
          const reply = await chrome.runtime.sendMessage({ kind: 'nabu/start', tabId: tab.id });
          return reply.ok ? null : reply.error;
        }
        """,
        origin);

    public static async Task WaitForStepsAsync(IPage popup, int count) =>
        await Assertions.Expect(popup.Locator("#steps")).ToHaveTextAsync(count.ToString(System.Globalization.CultureInfo.InvariantCulture), new() { Timeout = 15_000 });

    /// <summary>
    /// A person takes the better part of a second between actions; Playwright takes milliseconds. Chrome allows about
    /// two screenshots a second, and actions closer together than 300 ms share one by design.
    /// </summary>
    public static Task HumanPauseAsync() => Task.Delay(700, TestContext.Current.CancellationToken);

    /// <summary>CAP-08: stops recording from the popup, waits for the guide's editor to open and returns the guide's id.</summary>
    public static async Task<Guid> StopAndOpenGuideAsync(Browser browser, IPage popup)
    {
        var editorOpened = browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.Contains("/guides/", StringComparison.Ordinal), Timeout = 90_000 });
        await popup.Locator("#stop").ClickAsync();
        var editor = await editorOpened;
        return Guid.Parse(editor.Url.Split('/')[^2]);
    }
}
