using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Jobs;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Email;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// SEC-19 and ADM-11 (ADR 0039): the Entra app registration can use a certificate; owners and admins see a banner from
/// 30 days before its credential expires and are emailed every day from 7 days before; editors see nothing.
/// </summary>
public sealed class EntraCredentialTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Ada = "ada@example.com";
    private const string Ed = "ed@example.com";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 3, 1, 9, 30, 0, TimeSpan.Zero));
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _owner?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task Admins_see_a_banner_from_30_days_before_the_client_secret_expires()
    {
        await StartAsync(Today.AddDays(31));
        using var ed = await _owner.AddMemberAsync(_factory, Ed, WorkspaceRole.Editor);

        (await _owner.OpenAsync("/")).QuerySelector("#credential-warning").Should().BeNull("31 days is not yet close");
        var settings = await _owner.OpenAsync("/Workspace/Settings");
        settings.QuerySelector("#credential-panel")!.TextContent.Should().Contain("Client secret");
        settings.QuerySelector("#credential-expires")!.TextContent.Trim().Should().NotBe("Not known");

        _clock.Advance(TimeSpan.FromDays(2));
        var banner = (await _owner.OpenAsync("/")).QuerySelector("#credential-warning");
        banner.Should().NotBeNull();
        banner!.GetAttribute("data-urgency").Should().Be("Soon");
        banner.TextContent.Should().Contain("The client secret that Nabu uses for Microsoft sign-in and email expires on").And.Contain("(in 29 days)");
        banner.QuerySelector("[role=status]").Should().NotBeNull();
        (await ed.OpenAsync("/")).QuerySelector("#credential-warning").Should().BeNull("only owners and admins can do something about it");

        // A month on, the sign-in cookie has expired too: sign in again.
        _clock.Advance(TimeSpan.FromDays(29));
        (await _owner.SignInAsync("owner@example.com")).StatusCode.Should().Be(System.Net.HttpStatusCode.Redirect);
        banner = (await _owner.OpenAsync("/Workspace/Members")).QuerySelector("#credential-warning");
        banner!.GetAttribute("data-urgency").Should().Be("Expired");
        banner.QuerySelector("[role=alert]")!.TextContent.Should().Contain("expired on");
    }

    [Fact]
    public async Task Owners_and_admins_are_emailed_once_a_day_from_7_days_before()
    {
        await StartAsync(Today.AddDays(9));
        using var ada = await _owner.AddMemberAsync(_factory, Ada, WorkspaceRole.Admin);
        using var ed = await _owner.AddMemberAsync(_factory, Ed, WorkspaceRole.Editor);
        var before = _factory.Outbox.Messages.Count;

        await RunExpiryTaskAsync();
        _factory.Outbox.Messages.Should().HaveCount(before, "9 days is not yet close enough for email");

        _clock.Advance(TimeSpan.FromDays(3));
        await RunExpiryTaskAsync();
        await RunExpiryTaskAsync();
        var notices = Notices();
        notices.Select(m => m.To).Should().BeEquivalentTo("owner@example.com", Ada);
        notices.Should().OnlyContain(m => m.Subject == "Microsoft sign-in for Nabu stops working in 6 days");
        notices[0].TextBody.Should().Contain("docs/microsoft-setup.md").And.Contain("/Workspace/Settings");

        // The next day brings one more, also after the secret has expired.
        _clock.Advance(TimeSpan.FromDays(1));
        await RunExpiryTaskAsync();
        Notices().Should().HaveCount(4);
        _clock.Advance(TimeSpan.FromDays(6));
        await RunExpiryTaskAsync();
        Notices().Where(m => m.Subject == "Microsoft sign-in for Nabu has stopped working").Should().HaveCount(2);
    }

    [Fact]
    public async Task A_certificate_replaces_the_client_secret()
    {
        var folder = Directory.CreateTempSubdirectory("nabu-entra-it-").FullName;
        try
        {
            using var key = RSA.Create(2048);
            using var certificate = new CertificateRequest("CN=Nabu integration test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(_clock.GetUtcNow().AddDays(-1), _clock.GetUtcNow().AddDays(20));
            var path = Path.Combine(folder, "entra.pfx");
            await File.WriteAllBytesAsync(path, certificate.Export(X509ContentType.Pfx, "pfx-password"), Ct);

            _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
            _factory.UseMicrosoft();
            _factory.Settings["Authentication:Microsoft:ClientSecret"] = string.Empty;
            _factory.Settings["Authentication:Microsoft:Certificate:Path"] = path;
            _factory.Settings["Authentication:Microsoft:Certificate:Password"] = "pfx-password";
            _factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(_clock));
            _owner = new TestBrowser(_factory);
            await _owner.SetupOwnerAsync(_factory);

            var settings = await _owner.OpenAsync("/Workspace/Settings");
            settings.QuerySelector("#credential-panel")!.TextContent.Should().Contain("Certificate").And.Contain(certificate.Thumbprint);
            (await _owner.OpenAsync("/")).QuerySelector("#credential-warning")!.TextContent.Should().Contain("The certificate that Nabu uses");

            // Graph email would use it too.
            _factory.Services.GetRequiredService<IOptions<Nabu.Infrastructure.Configuration.MicrosoftAuthenticationOptions>>().Value.Certificate.IsSet.Should().BeTrue();

            // Both a secret and a certificate is ambiguous: the server does not start.
            await using var both = new NabuAppFactory(sql.NewDatabaseConnectionString());
            both.UseMicrosoft();
            both.Settings["Authentication:Microsoft:Certificate:Path"] = path;
            var start = () => both.Server;
            start.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("not both");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private async Task StartAsync(DateOnly secretExpires)
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _factory.UseMicrosoft();
        _factory.Settings["Authentication:Microsoft:ClientSecretExpiresOn"] = secretExpires.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        _factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(_clock));
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory);
    }

    private async Task RunExpiryTaskAsync()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<EntraCredentialExpiryTask>().Single().RunAsync(Ct);
        }

        await _factory.RunJobsAsync();
    }

    private List<Core.Email.EmailMessage> Notices() =>
        [.. _factory.Outbox.Messages.Where(m => m.Subject.StartsWith("Microsoft sign-in for Nabu", StringComparison.Ordinal))];
}
