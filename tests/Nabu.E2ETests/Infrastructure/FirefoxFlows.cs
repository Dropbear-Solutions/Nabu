using System.Globalization;
using System.Text.Json;
using OpenQA.Selenium;
using OpenQA.Selenium.Firefox;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>CAP-19 (ADR 0048): steps with the extension in Firefox that several tests share.</summary>
internal static class FirefoxFlows
{
    /// <summary>Firefox and geckodriver; without them the test is skipped on a developer's computer, and fails in CI.</summary>
    public static (string Firefox, string Driver) FindOrSkip(string test)
    {
        var (firefox, driver, missing) = Firefox.Find();
        if (missing is not null)
        {
            if (Environment.GetEnvironmentVariable("CI") == "true")
            {
                throw new InvalidOperationException($"CI runs the Firefox tests: {missing} was not found.");
            }

            Assert.Skip($"{test}: {missing} was not found.");
        }

        return (firefox!, driver!);
    }

    /// <summary>
    /// The extension's settings window (opened when it is installed) and a window of its own for the pages a test works
    /// in. The account is created on the server's setup page, or signed in to if a test before made it; then the server
    /// is added in the extension's settings and the extension signs in through the server's page, with Firefox's
    /// redirect address. Ends in the pages' window.
    /// </summary>
    public static async Task<(string Extension, string Page)> ConnectAsync(FirefoxDriver driver, NabuServer server, TestAccount account)
    {
        var extension = driver.CurrentWindowHandle;
        await Firefox.WaitAsync(() => driver.Url.StartsWith(Firefox.ExtensionUrl("options/"), StringComparison.Ordinal), "the settings opened at install");
        driver.SwitchTo().NewWindow(WindowType.Window);
        var page = driver.CurrentWindowHandle;

        driver.Navigate().GoToUrl(server.BaseUrl + "/");
        await Firefox.WaitAsync(() => driver.Url.Contains("/Setup", StringComparison.Ordinal) || driver.Url.Contains("/Login", StringComparison.Ordinal), "the setup or sign-in page");
        if (driver.Url.Contains("/Setup", StringComparison.Ordinal))
        {
            driver.FindElement(By.Id("Input_SetupCode")).SendKeys(server.SetupCode());
            driver.FindElement(By.Id("Input_WorkspaceName")).SendKeys(account.WorkspaceName);
            driver.FindElement(By.Id("Input_DisplayName")).SendKeys(account.DisplayName);
            driver.FindElement(By.Id("Input_Email")).SendKeys(account.Email);
            driver.FindElement(By.Id("Input_Password")).SendKeys(account.Password);
            driver.FindElement(By.Id("Input_ConfirmPassword")).SendKeys(account.Password);
            driver.FindElement(By.XPath("//button[normalize-space()='Create account and workspace']")).Click();
        }
        else
        {
            driver.FindElement(By.Id("Input_Email")).SendKeys(account.Email);
            driver.FindElement(By.Id("Input_Password")).SendKeys(account.Password);
            driver.FindElement(By.XPath("//button[normalize-space()='Sign in']")).Click();
        }

        await Firefox.WaitAsync(() => driver.FindElements(By.TagName("h1")).Any(h => h.Text == account.WorkspaceName), "the workspace");

        driver.SwitchTo().Window(extension);
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("redirect-setting")).Text.EndsWith(Firefox.RedirectUri, StringComparison.Ordinal), "its redirect address");
        driver.FindElement(By.Id("server-url")).SendKeys(server.BaseUrl);
        driver.FindElement(By.CssSelector("#add-server button[type=submit]")).Click();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("message")).Text.Contains("Connected to", StringComparison.Ordinal), "the connected server");
        // The settings page shows the button once it has the server's details.
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("sign-in")) is { Displayed: true, Enabled: true }, "the sign-in button");
        driver.FindElement(By.Id("sign-in")).Click();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("signed-in")).Displayed, "the signed-in account", seconds: 60);
        driver.SwitchTo().Window(extension);
        driver.FindElement(By.Id("user-name")).Text.Should().Be(account.DisplayName);
        driver.SwitchTo().Window(page);
        return (extension, page);
    }

    /// <summary>
    /// Sends a command to the extension from its settings page (the current window), as the popup does; returns the error,
    /// if any. <paramref name="tabUrl"/> names the tab, by the start of its address, as Firefox's match patterns take no port.
    /// </summary>
    public static string? Command(FirefoxDriver driver, string kind, string? tabUrl = null, bool countdown = false) => (string?)driver.ExecuteAsyncScript(
        """
        const [kind, url, countdown, done] = arguments;
        (async () => {
          const message = { kind };
          if (url) {
            const tab = (await browser.tabs.query({})).find((t) => (t.url || '').startsWith(url));
            message.tabId = tab.id;
          }

          if (countdown) {
            message.countdown = true;
          }

          const reply = await browser.runtime.sendMessage(message);
          return reply.ok ? null : reply.error;
        })().then(done, (error) => done(String(error)));
        """,
        kind,
        tabUrl,
        countdown);

    /// <summary>The recording being made, as the popup sees it (RecordingStatus), or null: from the settings page.</summary>
    public static JsonElement? Recording(FirefoxDriver driver)
    {
        var json = (string?)driver.ExecuteAsyncScript(
            "const done = arguments[0]; browser.runtime.sendMessage({ kind: 'nabu/status' }).then((r) => done(JSON.stringify(r.value.recording ?? null)), (e) => done('null'));");
        var element = JsonDocument.Parse(json ?? "null").RootElement;
        return element.ValueKind == JsonValueKind.Null ? null : element;
    }

    /// <summary>Waits, in the extension's window, until the recording has <paramref name="count"/> steps; then goes back.</summary>
    public static async Task WaitForStepsAsync(FirefoxDriver driver, string extension, int count)
    {
        var current = driver.CurrentWindowHandle;
        driver.SwitchTo().Window(extension);
        await Firefox.WaitAsync(
            () => Convert.ToInt64(driver.ExecuteAsyncScript(
                "const done = arguments[0]; browser.runtime.sendMessage({ kind: 'nabu/status' }).then((r) => done(r.value.recording ? r.value.recording.steps : 0), () => done(0));"),
                CultureInfo.InvariantCulture) >= count,
            $"{count} steps");
        driver.SwitchTo().Window(current);
    }

    /// <summary>A person takes the better part of a second between actions (see <see cref="ExtensionFlows.HumanPauseAsync"/>).</summary>
    public static Task HumanPauseAsync() => Task.Delay(700, TestContext.Current.CancellationToken);
}
