using Microsoft.Playwright;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>
/// Chromium (Playwright) with a fresh profile, optionally with the Nabu extension loaded. CAP-18: set
/// <c>NABU_E2E_CHANNEL=msedge</c> to run the same tests in Microsoft Edge (installed, as on GitHub's Ubuntu runners)
/// instead of Playwright's Chromium.
/// </summary>
public sealed class Browser : IAsyncDisposable
{
    private readonly IPlaywright _playwright;
    private readonly string _profile;

    private Browser(IPlaywright playwright, IBrowserContext context, string profile, string? extensionId)
    {
        _playwright = playwright;
        Context = context;
        _profile = profile;
        ExtensionId = extensionId;
    }

    public IBrowserContext Context { get; }

    public string? ExtensionId { get; }

    /// <summary>Console errors from every page, including CSP violations, and uncaught script errors.</summary>
    public List<string> ConsoleErrors { get; } = [];

    /// <summary>The browser the tests run in: Playwright's Chromium, or <c>msedge</c> (Microsoft Edge) when asked for.</summary>
    public static string Channel { get; } =
        Environment.GetEnvironmentVariable("NABU_E2E_CHANNEL") is { Length: > 0 } channel ? channel : "chromium";

    public static async Task<Browser> LaunchAsync(bool withExtension)
    {
        var playwright = await Playwright.CreateAsync();
        var profile = Path.Combine(Path.GetTempPath(), "nabu-e2e-profile", Guid.NewGuid().ToString("N"));
        var args = new List<string>
        {
            // The server's certificate is made by the test; Chromium would otherwise refuse it.
            "--ignore-certificate-errors",
        };
        string? extensionId = null;
        if (withExtension)
        {
            var extension = Paths.ExtensionBuild();
            args.Add($"--disable-extensions-except={extension}");
            args.Add($"--load-extension={extension}");
            extensionId = File.ReadAllText(Path.Combine(extension, "extension-id.txt")).Trim();
        }

        var context = await playwright.Chromium.LaunchPersistentContextAsync(profile, new BrowserTypeLaunchPersistentContextOptions
        {
            // The full Chromium (or Edge) in its new headless mode: extensions do not load in the headless shell.
            Channel = Channel,
            Headless = Environment.GetEnvironmentVariable("NABU_E2E_HEADED") != "1",
            Args = args,
            ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
            Locale = "en-GB",
        });
        context.SetDefaultTimeout(20_000);
        var browser = new Browser(playwright, context, profile, extensionId);
        context.Page += (_, page) => browser.Watch(page);
        foreach (var page in context.Pages)
        {
            browser.Watch(page);
        }

        if (extensionId is not null)
        {
            // The extension opens its options page when it is installed, and Chrome may do that by navigating a blank
            // tab a test has just opened. Let it settle first.
            var options = $"chrome-extension://{extensionId}/options/";
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!context.Pages.Any(p => p.Url.StartsWith(options, StringComparison.Ordinal)) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }

        return browser;
    }

    public string ExtensionUrl(string path) => $"chrome-extension://{ExtensionId}/{path}";

    private void Watch(IPage page)
    {
        page.Console += (_, message) =>
        {
            if (message.Type == "error")
            {
                ConsoleErrors.Add($"{page.Url}: {message.Text}");
            }
        };
        page.PageError += (_, error) => ConsoleErrors.Add($"{page.Url}: uncaught {error}");
    }

    /// <summary>
    /// Saves a full-page screenshot when <c>NABU_E2E_SCREENSHOTS</c> names a folder, for looking at the pages a run
    /// went through (and for documentation). Does nothing otherwise.
    /// </summary>
    public static async Task CaptureAsync(IPage page, string name)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (Environment.GetEnvironmentVariable("NABU_E2E_SCREENSHOTS") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            await page.ScreenshotAsync(new() { Path = Path.Combine(folder, name + ".png"), FullPage = true });
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Context.CloseAsync();
        _playwright.Dispose();
        try
        {
            Directory.Delete(_profile, recursive: true);
        }
        catch (IOException)
        {
            // Chromium may still hold a file for a moment; the folder is in the temp directory.
        }
    }
}
