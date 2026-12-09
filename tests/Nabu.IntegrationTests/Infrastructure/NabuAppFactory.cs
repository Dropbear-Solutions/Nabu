using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nabu.Core.Email;
using Nabu.Infrastructure.Jobs;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>The real application on its own database and blob folder.</summary>
public partial class NabuAppFactory(string connectionString) : WebApplicationFactory<Program>
{
    /// <summary>
    /// Every test host watches its configuration and static files. With inotify each watcher is an inotify instance, and
    /// a full run starts hundreds of hosts, more than a CI runner allows (128 per user). Polling uses none. Set before
    /// the first host is built: the configuration files are watched as soon as the builder is made.
    /// </summary>
    static NabuAppFactory() => Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "true");

    /// <summary>An administrator's connection to the test database, for tests that look at it directly.</summary>
    public string ConnectionString { get; } = connectionString;

    /// <summary>How many factories are open on each database, so its last one can drop it.</summary>
    private static readonly ConcurrentDictionary<string, int> OpenFactories = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _database = Open(connectionString);

    /// <summary>The app's own connections (ADR 0023), set when the host is created.</summary>
    public (string App, string Audit) AppConnectionStrings { get; private set; }

    public string BlobRoot { get; } = Path.Combine(Path.GetTempPath(), "nabu-it", Guid.NewGuid().ToString("N"));

    /// <summary>Every log line the application writes.</summary>
    public CapturingLoggerProvider Logs { get; } = new();

    /// <summary>Extra settings applied on top of the test defaults.</summary>
    public Dictionary<string, string?> Settings { get; } = [];

    /// <summary>Extra service overrides applied after the application's own registrations.</summary>
    public List<Action<IServiceCollection>> ServiceOverrides { get; } = [];

    /// <summary>When true, delivered email lands in <see cref="Outbox"/> instead of a real provider.</summary>
    public bool CaptureEmail { get; set; }

    public EmailOutbox Outbox { get; } = new();

    /// <summary>The one-time setup code the server printed in its log (ADR 0003).</summary>
    public string SetupCode()
    {
        _ = Server;
        var match = SetupCodePattern().Match(Logs.AllText);
        match.Success.Should().BeTrue("the server should log a setup code while it has no accounts");
        return match.Groups[1].Value;
    }

    /// <summary>Runs queued background jobs (such as email) until none are due.</summary>
    public async Task<int> RunJobsAsync()
    {
        var processor = Services.GetRequiredService<JobProcessor>();
        var count = 0;
        while (await processor.ProcessNextAsync("test", TestContext.Current.CancellationToken))
        {
            count++;
        }

        return count;
    }

    /// <summary>The queued and finished jobs of one type, oldest first.</summary>
    public async Task<IReadOnlyList<Nabu.Core.Jobs.Job>> JobsAsync(string type)
    {
        await using var scope = Services.CreateAsyncScope();
        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Data.NabuDbContext>().Jobs.Where(j => j.Type == type).OrderBy(j => j.CreatedUtc),
            TestContext.Current.CancellationToken);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        AppConnectionStrings = TestDatabases.Provision(ConnectionString);
        builder.UseSetting("ConnectionStrings:Default", AppConnectionStrings.App);
        builder.UseSetting("ConnectionStrings:Audit", AppConnectionStrings.Audit);
        builder.UseSetting("PublicBaseUrl", "https://nabu.test");
        builder.UseSetting("Storage:LocalDisk:RootPath", BlobRoot);
        builder.UseSetting("Proxy:Mode", "None");
        builder.UseSetting("Authentication:Microsoft:Enabled", "false");
        builder.UseSetting("Email:Provider", "Smtp");
        builder.UseSetting("Email:FromAddress", "nabu@nabu.test");
        builder.UseSetting("Email:Smtp:Host", "localhost");
        builder.UseSetting("Email:Smtp:Port", "2525");
        builder.UseSetting("Email:Smtp:Security", "None");

        // Tests process jobs explicitly with JobProcessor so they are deterministic.
        builder.UseSetting("Jobs:WorkerEnabled", "false");

        // Many sign-ins from one test client; the rate-limit tests lower these again.
        builder.UseSetting("RateLimiting:SignInPermitLimit", "1000");
        builder.UseSetting("RateLimiting:EmailPermitLimit", "1000");
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        builder.ConfigureServices(services =>
        {
            if (CaptureEmail)
            {
                services.AddSingleton(Outbox);
                services.AddScoped<IEmailSender, OutboxEmailSender>();
            }

            foreach (var configure in ServiceOverrides)
            {
                configure(services);
            }
        });
    }

    [GeneratedRegex(@"setup code: (\w{4}-\w{4}-\w{4})")]
    private static partial Regex SetupCodePattern();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Directory.Exists(BlobRoot))
        {
            Directory.Delete(BlobRoot, recursive: true);
        }

        if (OpenFactories.AddOrUpdate(_database, 0, (_, open) => open - 1) <= 0 && SqlServerFixture.Disposable.TryRemove(_database, out _))
        {
            OpenFactories.TryRemove(_database, out _);
            await DropDatabaseAsync();
        }

        GC.SuppressFinalize(this);
    }

    private static string Open(string connectionString)
    {
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        OpenFactories.AddOrUpdate(database, 1, (_, open) => open + 1);
        return database;
    }

    /// <summary>
    /// Drops a database <see cref="SqlServerFixture.NewDatabaseConnectionString"/> made, with its audit database and
    /// the app's login, once no factory uses it. A failure is only reported: the test has passed by then.
    /// </summary>
    private async Task DropDatabaseAsync()
    {
        try
        {
            foreach (var pooled in new[] { ConnectionString, AppConnectionStrings.App, AppConnectionStrings.Audit })
            {
                if (!string.IsNullOrEmpty(pooled))
                {
                    await using var connection = new SqlConnection(pooled);
                    SqlConnection.ClearPool(connection);
                }
            }

            await using var master = new SqlConnection(new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" }.ConnectionString);
            await master.OpenAsync();
            await using var drop = master.CreateCommand();
            drop.CommandText = """
                DECLARE @sql nvarchar(max) = N'';
                SELECT @sql += N'ALTER DATABASE ' + QUOTENAME(name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(name) + N';'
                FROM sys.databases WHERE name IN (@database, @database + N'_audit');
                SELECT @sql += N'DROP LOGIN ' + QUOTENAME(name) + N';' FROM sys.server_principals WHERE name = N'app_' + @database;
                EXEC (@sql);
                """;
            drop.Parameters.AddWithValue("@database", _database);
            await drop.ExecuteNonQueryAsync();
        }
        catch (SqlException e)
        {
            TestContext.Current.SendDiagnosticMessage($"The test database {_database} was not dropped: {e.Message}");
        }
    }
}

/// <summary>Class fixture: one started application (fresh database) per test class.</summary>
public class AppFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString());

    public virtual ValueTask InitializeAsync()
    {
        // Creating the server runs startup, which applies the migrations.
        _ = Factory.Server;
        return ValueTask.CompletedTask;
    }

    public virtual async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
