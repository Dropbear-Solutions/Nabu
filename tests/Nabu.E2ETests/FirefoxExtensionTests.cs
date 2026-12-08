using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using OpenQA.Selenium;

namespace Nabu.E2ETests;

/// <summary>
/// CAP-19 (ADR 0048) end to end in Firefox, driven with Selenium WebDriver and geckodriver: the extension's Firefox build
/// is installed, connects to the server, signs in through the server's own page with Firefox's redirect address, records
/// a page (a click, typing and another click, each with a screenshot), uploads it, and the server makes the guide. The
/// person records in strict mode (PRV-04, ADR 0047), so the page's email address and card number are blurred in Firefox
/// before upload: Tesseract reads the page's heading in every uploaded screenshot, and neither value. Without Firefox and
/// geckodriver the test is skipped on a developer's computer, and fails in CI, where GitHub's runners have both.
/// </summary>
public sealed class FirefoxExtensionTests(FirefoxServerFixture fixture) : IClassFixture<FirefoxServerFixture>
{
    /// <summary>What strict mode must leave unreadable in what Firefox uploads.</summary>
    private static readonly string[] Sensitive = ["lena.fischer@acmebank.test", "4111 1111 1111 1111"];

    [Fact]
    public async Task Records_a_process_in_Firefox_in_strict_mode_and_creates_a_guide()
    {
        var (firefoxPath, driverPath, missing) = Firefox.Find();
        if (missing is not null)
        {
            if (Environment.GetEnvironmentVariable("CI") == "true")
            {
                throw new InvalidOperationException($"CI runs the Firefox test: {missing} was not found.");
            }

            Assert.Skip($"Firefox end-to-end test: {missing} was not found.");
        }

        var server = fixture.Server;
        var account = TestAccount.Owner;
        using var pages = new TestPages(new() { ["/expenses"] = ExpensesPage });
        using var firefox = Firefox.Launch(firefoxPath!, driverPath!);
        var driver = firefox.Driver;

        // The extension opens its settings when it is installed, in the empty first tab (WebDriver may not open an
        // extension's page itself). The pages it records go in a window of their own.
        var extension = driver.CurrentWindowHandle;
        await Firefox.WaitAsync(() => driver.Url.StartsWith(Firefox.ExtensionUrl("options/"), StringComparison.Ordinal), "the settings opened at install");
        driver.SwitchTo().NewWindow(WindowType.Window);
        var page = driver.CurrentWindowHandle;

        // The owner sets up the server in Firefox, which keeps the session the extension's sign-in uses.
        driver.Navigate().GoToUrl(server.BaseUrl + "/");
        await Firefox.WaitAsync(() => driver.Url.Contains("/Setup", StringComparison.Ordinal), "the setup page");
        driver.FindElement(By.Id("Input_SetupCode")).SendKeys(server.SetupCode());
        driver.FindElement(By.Id("Input_WorkspaceName")).SendKeys(account.WorkspaceName);
        driver.FindElement(By.Id("Input_DisplayName")).SendKeys(account.DisplayName);
        driver.FindElement(By.Id("Input_Email")).SendKeys(account.Email);
        driver.FindElement(By.Id("Input_Password")).SendKeys(account.Password);
        driver.FindElement(By.Id("Input_ConfirmPassword")).SendKeys(account.Password);
        driver.FindElement(By.XPath("//button[normalize-space()='Create account and workspace']")).Click();
        await Firefox.WaitAsync(() => driver.FindElements(By.TagName("h1")).Any(h => h.Text == account.WorkspaceName), "the new workspace");

        // The page to record, in front in its window. Seen without Nabu, Tesseract reads its sensitive values, so the check
        // of what Nabu uploads below means something.
        driver.Navigate().GoToUrl(pages.Url("/expenses"));
        var plain = Uploads.Normalise(await Uploads.ReadTextAsync(((ITakesScreenshot)driver).GetScreenshot().AsByteArray));
        foreach (var value in Sensitive.Select(Uploads.Normalise))
        {
            Windows(value).Where(plain.Contains).Should().NotBeEmpty($"Tesseract reads {value} in a screenshot of the page itself");
        }

        // The extension's settings, in the other window: Firefox's redirect address, the server, signing in.
        driver.SwitchTo().Window(extension);
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("redirect-setting")).Text.EndsWith(Firefox.RedirectUri, StringComparison.Ordinal), "its redirect address");
        driver.FindElement(By.Id("server-url")).SendKeys(server.BaseUrl);
        driver.FindElement(By.CssSelector("#add-server button[type=submit]")).Click();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("message")).Text.Contains("Connected to", StringComparison.Ordinal), "the connected server");
        driver.FindElement(By.Id("sign-in")).Click();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("signed-in")).Displayed, "the signed-in account", seconds: 60);
        driver.SwitchTo().Window(extension);
        driver.FindElement(By.Id("user-name")).Text.Should().Be(account.DisplayName);

        // PRV-04: the person always records in strict mode.
        driver.FindElement(By.Id("strict-mode")).Click();
        driver.FindElement(By.CssSelector("#privacy-form button[type=submit]")).Click();
        await Firefox.WaitAsync(() => driver.FindElement(By.Id("message")).Text.StartsWith("Saved.", StringComparison.Ordinal), "the saved settings");

        // Record: started as the popup does, then the person works in the page.
        Command(driver, "nabu/start", tabUrl: pages.Url("/")).Should().BeNull();
        await WaitForStepsAsync(driver, extension, 1);
        driver.SwitchTo().Window(page);
        await Task.Delay(700, TestContext.Current.CancellationToken);
        driver.FindElement(By.Id("new")).Click();
        await Task.Delay(700, TestContext.Current.CancellationToken);
        driver.FindElement(By.Id("merchant")).SendKeys("Coffee shop" + Keys.Tab);
        await Task.Delay(700, TestContext.Current.CancellationToken);
        driver.FindElement(By.Id("save")).Click();
        await WaitForStepsAsync(driver, extension, 4);
        driver.SwitchTo().Window(extension);
        Command(driver, "nabu/stop").Should().BeNull();

        // The guide is made from the upload.
        Guid guideId = Guid.Empty;
        await Firefox.WaitAsync(() => (guideId = GuideIdAsync(server).GetAwaiter().GetResult()) != Guid.Empty, "the guide", seconds: 90);
        (await Uploads.StepTextsAsync(server, guideId)).Select(s => s.Split(" | ")[0]).Should().Equal(
            "Go to Expenses",
            "Click the New expense button",
            "Type \"Coffee shop\" into Merchant",
            "Click the Save expense button");
        var screenshots = Uploads.Steps(server).Where(s => s.Image != null).Select(s => s.Image!).ToList();
        screenshots.Should().HaveCountGreaterThanOrEqualTo(3, "Firefox takes the screenshots too");

        // PRV-04: what Firefox uploaded shows the page, and none of what strict mode blurs on the computer.
        foreach (var (image, index) in screenshots.Select((image, i) => (image, i)))
        {
            if (Environment.GetEnvironmentVariable("NABU_E2E_SCREENSHOTS") is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
                await File.WriteAllBytesAsync(Path.Combine(folder, $"firefox-upload-{index + 1}.png"), image, TestContext.Current.CancellationToken);
            }

            var text = Uploads.Normalise(await Uploads.ReadTextAsync(image));
            text.Should().Contain("EXPENSES", "the screenshot is readable where nothing is sensitive");
            foreach (var value in Sensitive.Select(Uploads.Normalise))
            {
                Windows(value).Where(text.Contains).Should().BeEmpty($"no part of {value} may be readable in a screenshot Firefox uploaded");
            }
        }
    }

    /// <summary>Every run of 8 letters and digits of a value: reading any of them would give part of it away.</summary>
    private static IEnumerable<string> Windows(string normalised) =>
        Enumerable.Range(0, normalised.Length - 7).Select(i => normalised.Substring(i, 8));

    /// <summary>Sends a command to the extension from its page, as the popup does; returns the error, if any.</summary>
    private static string? Command(OpenQA.Selenium.Firefox.FirefoxDriver driver, string kind, string? tabUrl = null) => (string?)driver.ExecuteAsyncScript(
        """
        const [kind, url, done] = arguments;
        (async () => {
          const message = { kind };
          if (url) {
            // Firefox's match patterns take no port: find the tab by its address.
            const tab = (await browser.tabs.query({})).find((t) => (t.url || '').startsWith(url));
            message.tabId = tab.id;
          }

          const reply = await browser.runtime.sendMessage(message);
          return reply.ok ? null : reply.error;
        })().then(done, (error) => done(String(error)));
        """,
        kind,
        tabUrl);

    private static async Task WaitForStepsAsync(OpenQA.Selenium.Firefox.FirefoxDriver driver, string extension, int count)
    {
        var current = driver.CurrentWindowHandle;
        driver.SwitchTo().Window(extension);
        await Firefox.WaitAsync(
            () => Convert.ToInt64(driver.ExecuteAsyncScript(
                "const done = arguments[0]; browser.runtime.sendMessage({ kind: 'nabu/status' }).then((r) => done(r.value.recording ? r.value.recording.steps : 0), () => done(0));"),
                System.Globalization.CultureInfo.InvariantCulture) >= count,
            $"{count} steps");
        driver.SwitchTo().Window(current);
    }

    private static async Task<Guid> GuideIdAsync(NabuServer server)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        return await db.Guides.OrderByDescending(g => g.CreatedUtc).Select(g => g.Id).FirstOrDefaultAsync(TestContext.Current.CancellationToken);
    }

    private const string ExpensesPage =
        """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Expenses</title><style>html { background: #fdf1d6; } body { font-family: sans-serif; margin: 20px; }</style></head>
        <body>
          <h1>Expenses</h1>
          <p style="font-size: 20px">Approver: lena.fischer@acmebank.test</p>
          <p style="font-size: 20px">Company card: 4111 1111 1111 1111</p>
          <button type="button" id="new">New expense</button>
          <p><label for="merchant">Merchant</label> <input id="merchant"></p>
          <button type="button" id="save">Save expense</button>
        </body>
        </html>
        """;
}
