using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Configuration;

namespace Nabu.IntegrationTests.Platform;

/// <summary>
/// DEP-09 (ADR 0051): <c>backup</c> writes both databases and every stored file with a manifest; <c>restore</c> puts
/// them back as they were, guides and files alike, and Nabu's login works with the restored databases.
/// </summary>
public sealed class BackupTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly string _backups = Path.Combine(Path.GetTempPath(), "nabu-backups-" + Guid.NewGuid().ToString("N"));
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _factory.Settings["ConnectionStrings:Admin"] = _factory.ConnectionString;
        _factory.Settings["Backup:Path"] = _backups;

        // SQL Server runs in its own container here, as in Docker Compose: it writes its backups to a folder of its own.
        _factory.Settings["Backup:SqlServerPath"] = "/var/opt/mssql/data";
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
    public async Task A_backup_brings_back_the_databases_and_the_files_as_they_were()
    {
        var kept = await _factory.CreateGuideAsync("owner@example.com", "Before the backup", uniqueImage: true);
        using var backup = new StringWriter();
        (await BackupCommands.BackupAsync(_factory.Services, backup)).Should().Be(BackupCommands.Done, backup.ToString());
        var name = Directory.GetDirectories(_backups).Select(Path.GetFileName).Should().ContainSingle().Subject!;
        var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_backups, name, BackupManifest.FileName), Ct)).RootElement;
        manifest.GetProperty("format").GetString().Should().Be("nabu-backup");
        manifest.GetProperty("files").GetInt32().Should().BePositive();
        File.Exists(Path.Combine(_backups, name, "files", kept.ImageKey.Replace('/', Path.DirectorySeparatorChar))).Should().BeTrue();

        // Things change after the backup: a guide is added, and a stored file is lost.
        await _factory.CreateGuideAsync("owner@example.com", "After the backup");
        var blobs = _factory.Services.GetRequiredService<IBlobStore>();
        await blobs.DeleteAsync(kept.ImageKey, Ct);

        using var restore = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], restore)).Should().Be(BackupCommands.Done, restore.ToString());
        SqlConnection.ClearAllPools();

        var titles = await GuideData.QueryAsync(_factory, db => db.Guides.Select(g => g.Title).ToListAsync(Ct));
        titles.Should().Contain("Before the backup").And.NotContain("After the backup");
        (await blobs.ExistsAsync(kept.ImageKey, Ct)).Should().BeTrue("the files come back with the databases");
        (await _owner.OpenAsync($"/guides/{kept.Id}")).Title.Should().Contain("Before the backup", "Nabu's own login works with the restored database");

        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name], TextWriter.Null)).Should().Be(BackupCommands.Usage, "--yes is required");
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", "../escape", "--yes"], TextWriter.Null)).Should().Be(BackupCommands.Failed);
    }

    [Fact]
    public async Task A_backup_restored_onto_a_fresh_install_gives_the_same_content()
    {
        // v0.5 acceptance: a second server, with databases of other names and an empty file store, becomes the first.
        var guide = await _factory.CreateGuideAsync("owner@example.com", "Moving to a new server", uniqueImage: true);
        await _factory.AddSectionAsync(guide.Id, "Before you start", 0);
        var before = await ContentAsync(_factory);
        (await BackupCommands.BackupAsync(_factory.Services, TextWriter.Null)).Should().Be(BackupCommands.Done);
        var name = Directory.GetDirectories(_backups).Select(Path.GetFileName).Should().ContainSingle().Subject!;

        await using var fresh = new NabuAppFactory(sql.NewDatabaseConnectionString());
        fresh.Settings["ConnectionStrings:Admin"] = fresh.ConnectionString;
        fresh.Settings["Backup:Path"] = _backups;
        fresh.Settings["Backup:SqlServerPath"] = "/var/opt/mssql/data";
        (await fresh.Services.GetRequiredService<IBlobStore>().ExistsAsync(guide.ImageKey, Ct)).Should().BeFalse("the new server starts empty");

        using var restore = new StringWriter();
        (await BackupCommands.RestoreAsync(fresh.Services, ["restore", name, "--yes"], restore)).Should().Be(BackupCommands.Done, restore.ToString());
        SqlConnection.ClearAllPools();

        (await ContentAsync(fresh)).Should().BeEquivalentTo(before, options => options.WithStrictOrdering(), "every guide, step and file is as it was");
        using var owner = new TestBrowser(fresh);
        TestBrowser.IsRedirect((await owner.SignInAsync("owner@example.com")).StatusCode).Should().BeTrue("the accounts came across with their passwords");
        (await owner.OpenAsync($"/guides/{guide.Id}")).QuerySelector("img.step-image").Should().NotBeNull();
    }

    /// <summary>Every guide and step as stored, with the SHA-256 of each stored file a step shows.</summary>
    private static async Task<List<string>> ContentAsync(NabuAppFactory factory)
    {
        var steps = await GuideData.QueryAsync(factory, db => db.Steps.IgnoreQueryFilters()
            .Join(db.Guides.IgnoreQueryFilters(), s => s.GuideId, g => g.Id, (s, g) => new { g.Title, g.OwnerId, s.Id, s.SortOrder, s.Kind, s.InstructionHtml, s.ViewJson, s.ImageBlobKey })
            .OrderBy(s => s.Title).ThenBy(s => s.SortOrder)
            .ToListAsync(Ct));
        var blobs = factory.Services.GetRequiredService<IBlobStore>();
        var content = new List<string>();
        foreach (var step in steps)
        {
            var hash = "-";
            if (step.ImageBlobKey is { } key)
            {
                await using var stream = await blobs.OpenReadAsync(key, Ct);
                hash = stream is null ? "missing" : Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, Ct));
            }

            content.Add($"{step.Title}|{step.OwnerId}|{step.Id}|{step.SortOrder}|{step.Kind}|{step.InstructionHtml}|{step.ViewJson}|{step.ImageBlobKey}|{hash}");
        }

        return content;
    }
}
