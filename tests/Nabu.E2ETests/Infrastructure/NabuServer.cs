using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>
/// The real application on Kestrel over HTTPS at https://localhost:{port}, with its own database and blob folder and
/// the background job worker running, as in production. PublicBaseUrl is the address the browser uses.
/// </summary>
public sealed partial class NabuServer : WebApplicationFactory<Program>
{
    private readonly string _connectionString;
    private readonly X509Certificate2 _certificate = TestCertificate.Create();
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _services;

    /// <param name="connectionString">An administrator's connection string to the test class's own database.</param>
    /// <param name="extensionRedirectUri">The redirect URI the extension under test signs in with, if any.</param>
    /// <param name="settings">Settings of the test class's own, over the ones every server has.</param>
    /// <param name="services">Services of the test class's own, such as a stand-in for an AI provider.</param>
    public NabuServer(string connectionString, string? extensionRedirectUri, IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null)
    {
        _connectionString = connectionString;
        _settings = settings ?? new Dictionary<string, string?>();
        _services = services;
        ExtensionRedirectUri = extensionRedirectUri;
        Port = FreePort();
        BaseUrl = $"https://localhost:{Port}";
        UseKestrel(options => options.ListenLocalhost(Port, listen => listen.UseHttps(_certificate)));
        StartServer();
    }

    public int Port { get; }

    /// <summary>https://localhost:{port}, without a trailing slash.</summary>
    public string BaseUrl { get; }

    public string? ExtensionRedirectUri { get; }

    public string BlobRoot { get; } = Path.Combine(Path.GetTempPath(), "nabu-e2e", Guid.NewGuid().ToString("N"));

    public CapturingLoggerProvider Logs { get; } = new();

    public RequestRecorder Requests { get; } = new();

    public string SetupCode()
    {
        var match = SetupCodePattern().Match(Logs.AllText);
        match.Success.Should().BeTrue("the server should log a setup code while it has no accounts");
        return match.Groups[1].Value;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // Serve wwwroot (Bootstrap, jQuery, site scripts) from the build output, as the published app does.
        builder.UseStaticWebAssets();
        var (app, audit) = TestDatabases.Provision(_connectionString);
        builder.UseSetting("ConnectionStrings:Default", app);
        builder.UseSetting("ConnectionStrings:Audit", audit);
        builder.UseSetting("PublicBaseUrl", BaseUrl);
        builder.UseSetting("Storage:LocalDisk:RootPath", BlobRoot);
        builder.UseSetting("Proxy:Mode", "None");
        builder.UseSetting("Authentication:Microsoft:Enabled", "false");
        builder.UseSetting("Email:Provider", "Smtp");
        builder.UseSetting("Email:FromAddress", "nabu@localhost");
        builder.UseSetting("Email:Smtp:Host", "localhost");
        builder.UseSetting("Email:Smtp:Port", "2525");
        builder.UseSetting("Email:Smtp:Security", "None");
        builder.UseSetting("Jobs:PollInterval", "00:00:00.250");

        // EXT-03 (ADR 0065): webhook tests send to a receiver on this machine, which the operator must allow.
        builder.UseSetting("Webhooks:AllowedPrivateHosts:0", "127.0.0.1");
        builder.UseSetting("Webhooks:AllowHttp", "true");

        // SEC-11: a test class signs in more often than ten times a minute from one address, which the sign-in limit
        // would refuse. The limits themselves are tested by the integration tests.
        builder.UseSetting("RateLimiting:SignInPermitLimit", "1000");
        if (ExtensionRedirectUri is not null)
        {
            builder.UseSetting("Authentication:Extension:RedirectUris:0", ExtensionRedirectUri);
        }

        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter>(Requests);
            _services?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _certificate.Dispose();
        if (Directory.Exists(BlobRoot))
        {
            Directory.Delete(BlobRoot, recursive: true);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [GeneratedRegex(@"setup code: (\w{4}-\w{4}-\w{4})")]
    private static partial Regex SetupCodePattern();
}
