using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Configuration;

namespace Nabu.IntegrationTests.Platform;

/// <summary>
/// DEP-04 (ADR 0086): on Azure SQL, which keeps the databases' backups itself and cannot write one to a folder, a
/// backup holds every stored file and the time to restore the databases to. A plain restore refuses and says what to do;
/// <c>restore --files-only</c> checks the files and puts them back, leaving the databases (restored with Azure's
/// point-in-time restore) as they are. Taken here on the SQL Server container, told it is Azure SQL Database.
/// </summary>
public sealed class AzureSqlBackupTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly string _backups = Path.Combine(Path.GetTempPath(), "nabu-azure-backups-" + Guid.NewGuid().ToString("N"));
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _factory.Settings["ConnectionStrings:Admin"] = _factory.ConnectionString;
        _factory.Settings["Backup:Path"] = _backups;
        _factory.ServiceOverrides.Add(services => services.Replace(ServiceDescriptor.Singleton<SqlServerEngine, AzureSqlDatabaseEngine>()));
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _factory.DisposeAsync();
        if (Directory.Exists(_backups))
        {
            Directory.Delete(_backups, recursive: true);
        }
    }

    [Fact]
    public async Task On_Azure_SQL_a_backup_keeps_the_files_and_the_time_to_restore_the_databases_to()
    {
        var kept = await _factory.CreateGuideAsync("owner@example.com", "Before the Azure backup", uniqueImage: true);
        var before = DateTime.UtcNow;
        using var backup = new StringWriter();
        (await BackupCommands.BackupAsync(_factory.Services, backup)).Should().Be(BackupCommands.Done, backup.ToString());
        backup.ToString().Should().Contain("which keeps their backups itself").And.Contain("--files-only --yes");

        var name = Directory.GetDirectories(_backups).Select(Path.GetFileName).Should().ContainSingle().Subject!;
        var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_backups, name, BackupManifest.FileName), Ct)).RootElement;
        manifest.GetProperty("azurePointInTimeUtc").GetDateTime().Should().BeOnOrAfter(before.AddSeconds(-1)).And.BeOnOrBefore(DateTime.UtcNow);
        manifest.GetProperty("checksums").GetProperty("databaseBackups").EnumerateObject().Should().BeEmpty("Azure SQL writes no backup to a folder");
        File.Exists(Path.Combine(_backups, name, "files", kept.ImageKey.Replace('/', Path.DirectorySeparatorChar))).Should().BeTrue();

        // A plain restore cannot put Azure's databases back: it changes nothing and says what to do.
        await _factory.CreateGuideAsync("owner@example.com", "After the Azure backup");
        var blobs = _factory.Services.GetRequiredService<IBlobStore>();
        await blobs.DeleteAsync(kept.ImageKey, Ct);
        using var refused = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], refused)).Should().Be(BackupCommands.Failed);
        refused.ToString().Should().Contain("point-in-time restore to").And.Contain($"restore {name} --files-only --yes");
        (await blobs.ExistsAsync(kept.ImageKey, Ct)).Should().BeFalse("nothing was restored");

        // --files-only checks the files and puts them back; the databases are left as they are.
        using var restore = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--files-only", "--yes"], restore)).Should().Be(BackupCommands.Done, restore.ToString());
        SqlConnection.ClearAllPools();
        (await blobs.ExistsAsync(kept.ImageKey, Ct)).Should().BeTrue();
        var titles = await GuideData.QueryAsync(_factory, db => db.Guides.Select(g => g.Title).ToListAsync(Ct));
        titles.Should().Contain("After the Azure backup", "--files-only leaves the databases alone");
        (await _owner.OpenAsync($"/guides/{kept.Id}")).Title.Should().Contain("Before the Azure backup");
    }

    /// <summary>The SQL Server container, told to behave as Azure SQL Database.</summary>
    private sealed class AzureSqlDatabaseEngine : SqlServerEngine
    {
        public override Task<SqlEngineKind> DetectAsync(SqlConnection connection, CancellationToken cancellationToken) => Task.FromResult(SqlEngineKind.AzureSqlDatabase);
    }
}
