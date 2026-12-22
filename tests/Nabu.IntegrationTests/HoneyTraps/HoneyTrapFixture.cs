using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Email;
using Nabu.Core.HoneyTraps;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.HoneyTraps;

/// <summary>SEC-20: an app with honey traps on, alerts to <see cref="Security"/>, and a stand-in for Cloudflare.</summary>
public static class HoneyTrapApp
{
    public const string Security = "security@example.com";
    public const string ListName = "Nabu blocked addresses";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static NabuAppFactory WithHoneyTraps(this NabuAppFactory factory, FakeCloudflare? cloudflare = null, FakeTimeProvider? clock = null)
    {
        factory.CaptureEmail = true;
        factory.Settings["HoneyTraps:Enabled"] = "true";
        factory.Settings["HoneyTraps:Alerts:To"] = Security;
        factory.ServiceOverrides.Add(services => services.AddSingleton<IStartupFilter, TestClientAddress>());
        if (cloudflare is not null)
        {
            factory.Settings["HoneyTraps:Cloudflare:Enabled"] = "true";
            factory.Settings["HoneyTraps:Cloudflare:AccountId"] = FakeCloudflare.AccountId;
            factory.Settings["HoneyTraps:Cloudflare:ApiToken"] = FakeCloudflare.Token;
            factory.ServiceOverrides.Add(services => services.AddHttpClient(CloudflareAddressList.ClientName).ConfigurePrimaryHttpMessageHandler(() => cloudflare));
        }

        if (clock is not null)
        {
            factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(clock));
        }

        return factory;
    }

    /// <summary>A browser whose requests come from <paramref name="address"/>.</summary>
    public static TestBrowser From(this NabuAppFactory factory, string address)
    {
        var browser = new TestBrowser(factory);
        browser.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, address);
        return browser;
    }

    /// <summary>A GET as a browser makes it when a page of another site, or of Nabu's own, led it there.</summary>
    public static async Task<HttpResponseMessage> LedToAsync(this TestBrowser browser, string url, string site, string destination, string? purpose = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", site);
        request.Headers.Add("Sec-Fetch-Dest", destination);
        if (purpose is not null)
        {
            request.Headers.Add("Sec-Purpose", purpose);
        }

        return await browser.Client.SendAsync(request, Ct);
    }

    /// <summary>The alerts so far that say <paramref name="text"/>, once every job has run.</summary>
    public static async Task<IReadOnlyList<EmailMessage>> AlertsAsync(this NabuAppFactory factory, string text)
    {
        await factory.RunJobsAsync();
        return [.. factory.Outbox.AllTo(Security).Where(m => (m.Subject + m.TextBody).Contains(text, StringComparison.Ordinal))];
    }

    public static Task<List<HoneyTrapIncident>> IncidentsAsync(this NabuAppFactory factory, string address) =>
        factory.QueryAsync(db => db.HoneyTrapIncidents.AsNoTracking().Where(i => i.ClientIp == address).OrderBy(i => i.OccurredUtc).ToListAsync(Ct));

    public static Task<AccessBlock?> BlockOfAsync(this NabuAppFactory factory, string network) =>
        factory.QueryAsync(db => db.AccessBlocks.AsNoTracking().SingleOrDefaultAsync(b => b.Network == network, Ct));

    public static Task<AccessBlock?> BlockOfAsync(this NabuAppFactory factory, Guid userId) =>
        factory.QueryAsync(db => db.AccessBlocks.AsNoTracking().SingleOrDefaultAsync(b => b.UserId == userId, Ct));

    /// <summary>The hourly housekeeping of the honey traps, and the jobs it queues.</summary>
    public static async Task HousekeepAsync(this NabuAppFactory factory)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<HoneyTrapHousekeeping>().Single().RunAsync(Ct);
        }

        await factory.RunJobsAsync();
    }

    public static async Task<string> TextAsync(this HttpResponseMessage response) => WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
}

/// <summary>Class fixture: honey traps on with every kind of bait, Cloudflare's stand-in, and an owner of "Acme", the server's only workspace.</summary>
public sealed class HoneyTrapFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string DecoyAccount = "backup-admin@example.com";

    /// <summary>Listed as bait, but someone has an account with it.</summary>
    public const string RealAccount = "rita@example.com";

    public FakeCloudflare Cloudflare { get; } = new();

    public FakeMicrosoftAccounts Microsoft { get; private set; } = null!;

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString());

    public TestBrowser Owner { get; private set; } = null!;

    public Guid AcmeId { get; private set; }

    public Guid DecoyGuideId { get; } = Guid.NewGuid();

    public string DecoyToken { get; } = ApiTokenSecret.Create(ApiTokenKind.WorkspaceKey).Token;

    public async ValueTask InitializeAsync()
    {
        Factory.WithHoneyTraps(Cloudflare);
        Factory.AllowExtension();
        Microsoft = Factory.UseMicrosoft();
        Factory.Settings["HoneyTraps:Alerts:MaxPerHour"] = "1000";
        Factory.Settings["HoneyTraps:DecoyAccounts:Emails:0"] = DecoyAccount;
        Factory.Settings["HoneyTraps:DecoyAccounts:Emails:1"] = RealAccount;
        Factory.Settings["HoneyTraps:DecoyTokens:Tokens:0"] = DecoyToken;
        Factory.Settings["HoneyTraps:DecoyGuides:Ids:0"] = DecoyGuideId.ToString();
        Factory.Settings["HoneyTraps:NeverBlockUsers:0"] = "breakglass@example.com";
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory);
        AcmeId = await Factory.WorkspaceIdAsync("Acme");
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
        Cloudflare.Dispose();
    }
}
