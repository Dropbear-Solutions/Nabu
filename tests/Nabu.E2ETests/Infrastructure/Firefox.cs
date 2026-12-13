using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OpenQA.Selenium;
using OpenQA.Selenium.Firefox;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>
/// CAP-19 (ADR 0048): Firefox with the extension's Firefox test build (dist/e2e-firefox) installed, driven through
/// geckodriver with Selenium WebDriver, because Playwright cannot load Firefox extensions. Firefox and geckodriver are
/// found from <c>NABU_FIREFOX</c> and <c>NABU_GECKODRIVER</c>, else <c>GECKOWEBDRIVER</c> (set on GitHub's runners),
/// else the PATH. Selenium Manager, which can download drivers and sends usage statistics, is never run: the driver
/// and the browser are always given, and <c>SE_AVOID_STATS</c> is set as well.
/// </summary>
public sealed class Firefox : IDisposable
{
    /// <summary>The extension's id in Firefox (scripts/build.mjs, NABU_FIREFOX_ID).</summary>
    public const string ExtensionId = "nabu@benringrose.github.io";

    /// <summary>A fixed internal UUID, so the extension's pages have a known address (moz-extension://{uuid}/).</summary>
    public const string ExtensionUuid = "5d8c7f0e-3b1a-4c9e-9f42-6a1b2c3d4e5f";

    private Firefox(FirefoxDriver driver) => Driver = driver;

    public FirefoxDriver Driver { get; }

    /// <summary>
    /// Firefox's redirect address for the extension's sign-in (identity.getRedirectURL): the SHA-1 of its id, under
    /// extensions.allizom.org. Administrators add it to the server like Chrome's (docs/extension.md).
    /// </summary>
#pragma warning disable CA5350 // Not for security: SHA-1 is how Firefox names the redirect host, and the test must name it the same.
    public static string RedirectUri { get; } =
        $"https://{Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(ExtensionId)))}.extensions.allizom.org/";
#pragma warning restore CA5350

    /// <summary>The paths of Firefox and geckodriver, or why they could not be found.</summary>
    public static (string? Firefox, string? Driver, string? Missing) Find()
    {
        var firefox = Environment.GetEnvironmentVariable("NABU_FIREFOX") is { Length: > 0 } f ? f : OnPath("firefox");
        var driver = Environment.GetEnvironmentVariable("NABU_GECKODRIVER") is { Length: > 0 } g ? g
            : Environment.GetEnvironmentVariable("GECKOWEBDRIVER") is { Length: > 0 } dir && File.Exists(Path.Combine(dir, "geckodriver")) ? Path.Combine(dir, "geckodriver")
            : OnPath("geckodriver");
        var missing = firefox is null || !File.Exists(firefox) ? "Firefox (set NABU_FIREFOX)"
            : driver is null || !File.Exists(driver) ? "geckodriver (set NABU_GECKODRIVER)"
            : null;
        return (firefox, driver, missing);
    }

    /// <param name="firefox">Firefox's path.</param>
    /// <param name="geckodriver">geckodriver's path.</param>
    /// <param name="hosts">Host names Firefox resolves to this computer (<see cref="TestSites"/>), for pages on several sites.</param>
    public static Firefox Launch(string firefox, string geckodriver, IEnumerable<string>? hosts = null)
    {
        Environment.SetEnvironmentVariable("SE_AVOID_STATS", "true");
        // Recent Firefox (161 on the CI runners) refuses WebDriver commands in privileged pages, which include the
        // extension's own moz-extension:// pages this test works in, unless it is started with system access. That is
        // what geckodriver's --allow-system-access sets, and Firefox inherits it from geckodriver. Only this throwaway
        // test browser gets it.
        Environment.SetEnvironmentVariable("MOZ_REMOTE_ALLOW_SYSTEM_ACCESS", "1");
        var service = FirefoxDriverService.CreateDefaultService(Path.GetDirectoryName(geckodriver)!, Path.GetFileName(geckodriver));
        service.HideCommandPromptWindow = true;
        service.SuppressInitialDiagnosticInformation = true;
        var options = new FirefoxOptions { BinaryLocation = firefox, AcceptInsecureCertificates = true };
        if (Environment.GetEnvironmentVariable("NABU_E2E_HEADED") != "1")
        {
            options.AddArgument("-headless");
        }

        options.AddArgument("--width=1280");
        options.AddArgument("--height=800");
        options.SetPreference("extensions.webextensions.uuids", $"{{\"{ExtensionId}\":\"{ExtensionUuid}\"}}");
        // The browser's own pages (a welcome tab, an update check) stay quiet.
        options.SetPreference("browser.shell.checkDefaultBrowser", false);
        options.SetPreference("app.update.disabledForTesting", true);
        options.SetPreference("datareporting.policy.dataSubmissionEnabled", false);
        options.SetPreference("toolkit.telemetry.enabled", false);
        if (hosts is not null)
        {
            // CAP-14 and CAP-16 need pages on sites of their own: Firefox finds these names on this computer.
            options.SetPreference("network.dns.localDomains", string.Join(',', hosts));
        }

        if (Environment.GetEnvironmentVariable("NABU_E2E_GECKO_LOG") is { Length: > 0 } log)
        {
            // For finding out why something fails: geckodriver's log, with the browser's and the extension's console in it.
            service.LogPath = log;
            service.LogLevel = FirefoxDriverLogLevel.Debug;
            options.SetPreference("devtools.console.stdout.chrome", true);
            options.SetPreference("devtools.console.stdout.content", true);
        }
        var driver = new FirefoxDriver(service, options, TimeSpan.FromSeconds(90));
        driver.Manage().Timeouts().AsynchronousJavaScript = TimeSpan.FromSeconds(60);
        driver.InstallAddOnFromDirectory(Paths.FirefoxExtensionBuild(), temporary: true);
        return new Firefox(driver);
    }

    public static string ExtensionUrl(string path) => $"moz-extension://{ExtensionUuid}/{path}";

    /// <summary>Waits until <paramref name="condition"/> holds, or fails the test with <paramref name="what"/>.</summary>
    public static async Task WaitAsync(Func<bool> condition, string what, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            try
            {
                if (condition())
                {
                    return;
                }
            }
            catch (WebDriverException)
            {
                // Not there yet.
            }

            DateTime.UtcNow.Should().BeBefore(deadline, $"Firefox should show {what}");
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }

    public void Dispose() => Driver.Quit();

    private static string? OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Select(directory => Path.Combine(directory, program))
            .FirstOrDefault(File.Exists);
}

/// <summary>A plain web server on 127.0.0.1 for the pages Firefox records (Playwright's routing is Chromium's only).</summary>
public sealed class TestPages : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Dictionary<string, string> _pages;

    public TestPages(Dictionary<string, string> pages)
    {
        _pages = pages;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public int Port { get; }

    public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            var path = context.Request.Url?.AbsolutePath ?? "/";
            var body = _pages.TryGetValue(path, out var page) ? page : _pages.Values.First();
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }
}

/// <summary>
/// Pages on several sites for the tests in Firefox (CAP-11, CAP-14, CAP-16): one plain web server answers for every host
/// name in <c>pages</c>, which Firefox resolves to this computer (<see cref="Firefox.Launch"/> with the same names).
/// Each host has one page, whatever the path.
/// </summary>
public sealed class TestSites : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Dictionary<string, string> _pages;

    public TestSites(Dictionary<string, string> pages)
    {
        _pages = pages;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _listener.Prefixes.Add($"http://*:{Port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public int Port { get; }

    public IEnumerable<string> Hosts => _pages.Keys;

    /// <summary>The address of a page, which Firefox's match patterns know without the port.</summary>
    public string Url(string host, string path) => $"http://{host}:{Port}{path}";

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            var host = context.Request.Url?.Host ?? string.Empty;
            var found = _pages.TryGetValue(host, out var page);
            var bytes = Encoding.UTF8.GetBytes(found ? page! : "Not found");
            context.Response.StatusCode = found ? 200 : 404;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }
}
