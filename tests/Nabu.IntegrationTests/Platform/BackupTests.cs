using System.Security.Cryptography;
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
/// them back as they were, guides and files alike, and Nabu's login works with the restored databases. The manifest
/// holds the version and the SHA-256 of every file, and a restore checks them all before it changes anything.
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

        // DEP-09: the version of Nabu that made it, and the SHA-256 of every file, worked out here apart from Nabu.
        manifest.GetProperty("appVersion").GetString().Should().MatchRegex(@"^\d+\.\d+\.\d+");
        var checksums = manifest.GetProperty("checksums");
        checksums.GetProperty("algorithm").GetString().Should().Be("SHA-256");
        var files = checksums.GetProperty("files").EnumerateObject().ToList();
        files.Should().HaveCount(manifest.GetProperty("files").GetInt32());
        foreach (var file in files)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(_backups, name, "files", file.Name.Replace('/', Path.DirectorySeparatorChar)), Ct);
            file.Value.GetString().Should().Be(Convert.ToHexStringLower(SHA256.HashData(bytes)), file.Name);
        }

        files.Should().Contain(f => f.Name == kept.ImageKey);
        var databases = checksums.GetProperty("databaseBackups").EnumerateObject().ToList();
        databases.Select(d => d.Name).Should().BeEquivalentTo([manifest.GetProperty("database").GetString(), manifest.GetProperty("auditDatabase").GetString()]);
        foreach (var database in databases)
        {
            var bak = await sql.ReadFromContainerAsync($"/var/opt/mssql/data/{name}-{database.Name}.bak");
            database.Value.GetString().Should().Be(Convert.ToHexStringLower(SHA256.HashData(bak)), $"the backup of {database.Name}, as SQL Server wrote it");
        }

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
    public async Task A_restore_checks_every_file_first_and_refuses_a_backup_that_does_not_match()
    {
        // DEP-09: a file changed or missing, or a damaged database backup, and nothing is restored.
        await _factory.CreateGuideAsync("owner@example.com", "Before the backup", uniqueImage: true);
        await _factory.CreateGuideAsync("owner@example.com", "Also before the backup", uniqueImage: true);
        (await BackupCommands.BackupAsync(_factory.Services, TextWriter.Null)).Should().Be(BackupCommands.Done);
        var name = Directory.GetDirectories(_backups).Select(Path.GetFileName).Should().ContainSingle().Subject!;
        await _factory.CreateGuideAsync("owner@example.com", "After the backup");
        var manifestPath = Path.Combine(_backups, name, BackupManifest.FileName);
        var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, Ct)).RootElement;
        var keys = manifest.GetProperty("checksums").GetProperty("files").EnumerateObject().Select(f => f.Name).ToList();
        keys.Should().HaveCountGreaterThanOrEqualTo(2);
        string PathOf(string key) => Path.Combine(_backups, name, "files", key.Replace('/', Path.DirectorySeparatorChar));
        var changed = await File.ReadAllBytesAsync(PathOf(keys[0]), Ct);
        var missing = await File.ReadAllBytesAsync(PathOf(keys[1]), Ct);
        await File.WriteAllBytesAsync(PathOf(keys[0]), [.. changed, 0], Ct);
        File.Delete(PathOf(keys[1]));

        using var refused = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], refused)).Should().Be(BackupCommands.Failed);
        refused.ToString().Should().Contain($"Backup {name} does not match its manifest, so nothing was restored")
            .And.Contain($"files/{keys[0]}: changed").And.Contain($"files/{keys[1]}: missing");
        (await Titles()).Should().Contain("After the backup", "nothing was restored");

        // The files put right, the database's backup damaged: SQL Server's copy no longer has the manifest's SHA-256.
        await File.WriteAllBytesAsync(PathOf(keys[0]), changed, Ct);
        await File.WriteAllBytesAsync(PathOf(keys[1]), missing, Ct);
        var database = manifest.GetProperty("database").GetString()!;
        var bakPath = $"/var/opt/mssql/data/{name}-{database}.bak";
        var bak = await sql.ReadFromContainerAsync(bakPath);
        var damaged = bak.ToArray();
        damaged[damaged.Length / 2] ^= 0xFF;
        await sql.CopyToContainerAsync(damaged, bakPath);
        using var damagedOutput = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], damagedOutput)).Should().Be(BackupCommands.Failed);
        damagedOutput.ToString().Should().Contain($"the backup of database {database}").And.Contain("changed");
        (await Titles()).Should().Contain("After the backup", "nothing was restored");

        // All put right, it restores.
        await sql.CopyToContainerAsync(bak, bakPath);
        using var restored = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], restored)).Should().Be(BackupCommands.Done, restored.ToString());
        restored.ToString().Should().Contain("matches its manifest");
        SqlConnection.ClearAllPools();
        (await Titles()).Should().Contain("Before the backup").And.NotContain("After the backup");
    }

    [Fact]
    public async Task A_backup_made_before_checksums_is_checked_by_its_files_count_and_size()
    {
        // DEP-09: v0.5's manifests had no checksums; their backups still restore, checked by what the manifest says.
        await _factory.CreateGuideAsync("owner@example.com", "Before the backup", uniqueImage: true);
        (await BackupCommands.BackupAsync(_factory.Services, TextWriter.Null)).Should().Be(BackupCommands.Done);
        var name = Directory.GetDirectories(_backups).Select(Path.GetFileName).Should().ContainSingle().Subject!;
        var manifestPath = Path.Combine(_backups, name, BackupManifest.FileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, Ct))!.AsObject();
        var first = manifest["checksums"]!["files"]!.AsObject().First().Key;
        manifest.Remove("checksums");
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(), Ct);
        await _factory.CreateGuideAsync("owner@example.com", "After the backup");

        var path = Path.Combine(_backups, name, "files", first.Replace('/', Path.DirectorySeparatorChar));
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        await File.WriteAllBytesAsync(path, [.. bytes, 0], Ct);
        using var refused = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], refused)).Should().Be(BackupCommands.Failed);
        refused.ToString().Should().Contain("where the manifest says");

        await File.WriteAllBytesAsync(path, bytes, Ct);
        using var restored = new StringWriter();
        (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], restored)).Should().Be(BackupCommands.Done, restored.ToString());
        restored.ToString().Should().Contain("made before backups had checksums");
        SqlConnection.ClearAllPools();
        (await Titles()).Should().Contain("Before the backup").And.NotContain("After the backup");
    }

    private Task<List<string>> Titles() => GuideData.QueryAsync(_factory, db => db.Guides.Select(g => g.Title).ToListAsync(Ct));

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
