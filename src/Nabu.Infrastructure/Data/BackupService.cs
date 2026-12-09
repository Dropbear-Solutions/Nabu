using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Data;

/// <summary>DEP-09 (ADR 0051): section <c>Backup</c>: where backups are written, as this process and as SQL Server see it.</summary>
public sealed class BackupOptions
{
    public const string SectionName = "Backup";

    /// <summary>The folder backups go in, as Nabu sees it (a Docker volume in production).</summary>
    public string Path { get; set; } = "data/backups";

    /// <summary>
    /// The same folder as SQL Server sees it, where it writes the database backups; in Docker Compose the volume is
    /// mounted at both paths. Empty means the same as <see cref="Path"/> (SQL Server on this machine).
    /// </summary>
    public string SqlServerPath { get; set; } = string.Empty;
}

/// <summary>DEP-09: what a backup holds, written next to it as <c>manifest.json</c>.</summary>
public sealed record BackupManifest(
    string Format,
    int Version,
    string AppVersion,
    DateTime CreatedUtc,
    string LastMigration,
    string Database,
    string AuditDatabase,
    string StorageProvider,
    bool FilesEncrypted,
    int Files,
    long FileBytes)
{
    public const string FormatName = "nabu-backup";
    public const int CurrentVersion = 1;
    public const string FileName = "manifest.json";
}

/// <summary>
/// DEP-09 (ADR 0051): <c>backup</c> and <c>restore</c>, run with the administrator's connection like <c>db provision</c>
/// and never by the running server. A backup is a folder: SQL Server's own backups of Nabu's database and its audit
/// database (copy-only, so they do not disturb a backup routine the database administrator already runs), every stored
/// file byte for byte (encrypted ones stay sealed), and a manifest. Restoring puts both databases and the files back,
/// with the server stopped, then provisions again so Nabu's login matches the restored databases on any server.
/// </summary>
public sealed partial class BackupService(
    IConfiguration configuration,
    IOptions<BackupOptions> backupOptions,
    IOptions<StorageOptions> storageOptions,
    LocalDiskBlobStore disk,
    AzureBlobStore azure,
    NabuDbContext db,
    ILoggerFactory loggers,
    ILogger<BackupService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Writes a backup and returns its name (<c>nabu-yyyyMMdd-HHmmss</c>).</summary>
    public async Task<(string Name, BackupManifest Manifest)> BackupAsync(CancellationToken cancellationToken)
    {
        var (admin, main, audit) = Connections();
        var name = "nabu-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var folder = System.IO.Path.Combine(Root, name);
        Directory.CreateDirectory(folder);

        await using (var master = new SqlConnection(admin))
        {
            await master.OpenAsync(cancellationToken);
            foreach (var database in new[] { main, audit })
            {
                LogBackingUp(database);
                await ExecuteAsync(master, $"BACKUP DATABASE {Quote(database)} TO DISK = @file WITH COPY_ONLY, INIT, FORMAT, CHECKSUM", cancellationToken, ("@file", SqlServerFile(name, database)));
            }
        }

        var (files, bytes) = await CopyFilesOutAsync(System.IO.Path.Combine(folder, "files"), cancellationToken);
        var lastMigration = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).LastOrDefault() ?? string.Empty;
        var storage = storageOptions.Value;
        var manifest = new BackupManifest(
            BackupManifest.FormatName,
            BackupManifest.CurrentVersion,
            AppVersion,
            DateTime.UtcNow,
            lastMigration,
            main,
            audit,
            storage.IsAzureBlob ? StorageOptions.AzureBlobProvider : StorageOptions.LocalDiskProvider,
            storage.Encryption.Enabled,
            files,
            bytes);
        await File.WriteAllTextAsync(System.IO.Path.Combine(folder, BackupManifest.FileName), JsonSerializer.Serialize(manifest, Json), cancellationToken);
        LogDone(name, files);
        return (name, manifest);
    }

    /// <summary>
    /// Restores the backup <paramref name="name"/>: both databases (replaced), then provisioning, then the files. The
    /// server must be stopped. Refuses a backup made by a newer Nabu, whose database this version does not know.
    /// </summary>
    public async Task<BackupManifest> RestoreAsync(string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\']) >= 0 || name.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Name a backup in the backup folder, such as nabu-20261207-120000.");
        }

        var folder = System.IO.Path.Combine(Root, name);
        var manifestPath = System.IO.Path.Combine(folder, BackupManifest.FileName);
        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException($"There is no backup called {name} in {Root}.");
        }

        var manifest = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(manifestPath, cancellationToken), Json)
            ?? throw new InvalidOperationException("The backup's manifest cannot be read.");
        if (manifest.Format != BackupManifest.FormatName || manifest.Version > BackupManifest.CurrentVersion)
        {
            throw new InvalidOperationException("This is not a Nabu backup this version can read.");
        }

        var known = db.Database.GetMigrations().ToList();
        if (manifest.LastMigration.Length > 0 && !known.Contains(manifest.LastMigration))
        {
            throw new InvalidOperationException($"The backup was made by Nabu {manifest.AppVersion}, which is newer than this one ({AppVersion}): restore it with that version or a newer one.");
        }

        var (admin, main, audit) = Connections();
        await using (var master = new SqlConnection(admin))
        {
            await master.OpenAsync(cancellationToken);
            await RestoreDatabaseAsync(master, main, SqlServerFile(name, manifest.Database), cancellationToken);
            await RestoreDatabaseAsync(master, audit, SqlServerFile(name, manifest.AuditDatabase), cancellationToken);
        }

        // The restored databases' users may belong to another server's login: provisioning links them again.
        await new DatabaseProvisioner(loggers.CreateLogger<DatabaseProvisioner>()).ProvisionAsync(configuration, cancellationToken);
        await CopyFilesInAsync(System.IO.Path.Combine(folder, "files"), cancellationToken);
        LogRestored(name);
        return manifest;
    }

    private string Root => System.IO.Path.GetFullPath(backupOptions.Value.Path);

    /// <summary>
    /// Where SQL Server writes a database's backup: in the backup folder itself (which it can write to: the Docker image
    /// makes it so), not in the backup's own folder, which SQL Server could not create.
    /// </summary>
    private string SqlServerFile(string name, string database)
    {
        var sqlRoot = backupOptions.Value.SqlServerPath is { Length: > 0 } path ? path : Root;
        var separator = sqlRoot.Contains('\\', StringComparison.Ordinal) && !sqlRoot.Contains('/', StringComparison.Ordinal) ? "\\" : "/";
        return sqlRoot.TrimEnd('/', '\\') + separator + name + "-" + database + ".bak";
    }

    private (string Admin, string Main, string Audit) Connections()
    {
        var admin = configuration.GetConnectionString(DatabaseProvisioner.AdminConnectionName) is { Length: > 0 } value
            ? new SqlConnectionStringBuilder(value) { InitialCatalog = "master" }.ConnectionString
            : throw new InvalidOperationException("Backups need an administrator's connection: set ConnectionStrings__Admin, as for db provision.");
        var main = new SqlConnectionStringBuilder(configuration.GetConnectionString("Default")).InitialCatalog;
        var audit = new SqlConnectionStringBuilder(configuration.GetConnectionString(DatabaseProvisioner.AuditConnectionName)).InitialCatalog;
        return (admin, main, audit);
    }

    private static async Task RestoreDatabaseAsync(SqlConnection master, string database, string file, CancellationToken cancellationToken)
    {
        var files = new List<(string Logical, string Type)>();
        await using (var list = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @file", master))
        {
            list.Parameters.AddWithValue("@file", file);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                files.Add((reader.GetString(reader.GetOrdinal("LogicalName")), reader.GetString(reader.GetOrdinal("Type"))));
            }
        }

        // The backup's files go where the database's files are now, or where this server keeps databases.
        var existing = new List<(string Type, string Path)>();
        await using (var current = new SqlCommand("SELECT [type_desc], [physical_name] FROM sys.master_files WHERE [database_id] = DB_ID(@name) ORDER BY [file_id]", master))
        {
            current.Parameters.AddWithValue("@name", database);
            await using var reader = await current.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                existing.Add((reader.GetString(0) == "LOG" ? "L" : "D", reader.GetString(1)));
            }
        }

        string dataPath, logPath;
        await using (var paths = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(400)), CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(400))", master))
        await using (var reader = await paths.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            dataPath = reader.GetString(0);
            logPath = reader.GetString(1);
        }

        var moves = new List<string>();
        var parameters = new List<(string, string)> { ("@file", file), ("@name", database) };
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < files.Count; i++)
        {
            var (logical, type) = files[i];
            var target = existing.FirstOrDefault(e => e.Type == (type == "L" ? "L" : "D") && used.Add(e.Path)).Path
                ?? (type == "L" ? logPath : dataPath) + database + "_" + i.ToString(CultureInfo.InvariantCulture) + (type == "L" ? ".ldf" : ".mdf");
            moves.Add($"MOVE @logical{i} TO @target{i}");
            parameters.Add(($"@logical{i}", logical));
            parameters.Add(($"@target{i}", target));
        }

        // Offline first, so nothing connects between taking it and replacing it; the restore brings it back online.
        await ExecuteAsync(master, $"IF DB_ID(@name) IS NOT NULL ALTER DATABASE {Quote(database)} SET OFFLINE WITH ROLLBACK IMMEDIATE", cancellationToken, ("@name", database));
        await ExecuteAsync(master, $"RESTORE DATABASE {Quote(database)} FROM DISK = @file WITH REPLACE, CHECKSUM, {string.Join(", ", moves)}", cancellationToken, [.. parameters]);
    }

    private RawStore Raw => storageOptions.Value.IsAzureBlob ? new RawStore(azure, azure.ListEverythingAsync()) : new RawStore(disk, disk.ListEverythingAsync());

    private async Task<(int Files, long Bytes)> CopyFilesOutAsync(string folder, CancellationToken cancellationToken)
    {
        var raw = Raw;
        int files = 0;
        long bytes = 0;
        await foreach (var item in raw.Items.WithCancellation(cancellationToken))
        {
            await using var source = await raw.Store.OpenReadAsync(item.Key, cancellationToken);
            if (source is null)
            {
                continue;
            }

            var path = System.IO.Path.Combine(folder, item.Key.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            await using (var target = File.Create(path))
            {
                await source.CopyToAsync(target, cancellationToken);
                bytes += target.Length;
            }

            files++;
        }

        return (files, bytes);
    }

    private async Task CopyFilesInAsync(string folder, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        var store = Raw.Store;
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var key = System.IO.Path.GetRelativePath(folder, path).Replace(System.IO.Path.DirectorySeparatorChar, '/');
            if (!Nabu.Core.Storage.BlobKeys.IsValid(key))
            {
                continue;
            }

            await using var source = File.OpenRead(path);
            await store.PutAsync(key, source, cancellationToken);
        }
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, string Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        foreach (var (parameterName, value) in parameters)
        {
            command.Parameters.AddWithValue(parameterName, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string AppVersion =>
        typeof(BackupService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>The store the server uses, without encryption around it: files are copied as they are stored.</summary>
    private sealed record RawStore(Nabu.Core.Storage.IBlobStore Store, IAsyncEnumerable<Nabu.Core.Storage.BlobItem> Items);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backing up database {Database}.")]
    private partial void LogBackingUp(string database);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {Name} written, with {Files} files.")]
    private partial void LogDone(string name, int files);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {Name} restored.")]
    private partial void LogRestored(string name);
}
