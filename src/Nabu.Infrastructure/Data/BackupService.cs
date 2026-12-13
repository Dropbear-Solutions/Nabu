using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Security;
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

    /// <summary>
    /// NFR-09 (ADR 0087): an ML-KEM-768 public key (PEM, from <c>nabu keys new-ml-kem</c>). When set, every backup is
    /// sealed to it once written: each file, the database backups included, becomes <c>&lt;file&gt;.npqe</c>, and only
    /// the private key opens them. Not a secret; the private key belongs somewhere else.
    /// </summary>
    public string MlKemPublicKeyPath { get; set; } = string.Empty;

    /// <summary>The private key that opens sealed backups for <c>restore</c>, unless <c>--ml-kem-private-key</c> names one.</summary>
    public string MlKemPrivateKeyPath { get; set; } = string.Empty;

    /// <summary>
    /// The same private key as text: the PEM, or the base64 between its BEGIN and END lines on one line. Secret:
    /// supply it as the environment variable Backup__MlKemPrivateKey or a secret file of that name, only when restoring.
    /// </summary>
    public string MlKemPrivateKey { get; set; } = string.Empty;

    /// <summary>Whether backups are sealed to an ML-KEM public key.</summary>
    public bool SealsBackups => !string.IsNullOrWhiteSpace(MlKemPublicKeyPath);

    /// <summary>
    /// Reads <see cref="MlKemPublicKeyPath"/>. Throws an <see cref="InvalidOperationException"/> that says what is wrong
    /// when ML-KEM is not supported here or the file is missing, unreadable or not an ML-KEM-768 public key.
    /// </summary>
    public MLKem LoadPublicKey()
    {
        var path = MlKemPublicKeyPath;
        if (!MLKem.IsSupported)
        {
            throw new InvalidOperationException($"Backup:MlKemPublicKeyPath is set, but {MlKemKeys.NotSupportedMessage}");
        }

        try
        {
            return MlKemKeys.ReadPublicKey(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException($"Backup:MlKemPublicKeyPath is '{path}', but there is no such file.", ex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException($"Backup:MlKemPublicKeyPath is '{path}', but the file cannot be read: {ex.Message}", ex);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"Backup:MlKemPublicKeyPath is not usable: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Reads the private key that opens sealed backups: <paramref name="path"/> (from <c>--ml-kem-private-key</c>) when
    /// given, else <see cref="MlKemPrivateKeyPath"/> or <see cref="MlKemPrivateKey"/>; null when none is. Throws an
    /// <see cref="InvalidOperationException"/> that never repeats the key when it cannot be used.
    /// </summary>
    public MLKem? LoadPrivateKey(string? path)
    {
        var (setting, filePath) = !string.IsNullOrWhiteSpace(path) ? ("--ml-kem-private-key", path)
            : !string.IsNullOrWhiteSpace(MlKemPrivateKeyPath) ? ("Backup:MlKemPrivateKeyPath", MlKemPrivateKeyPath)
            : ("Backup:MlKemPrivateKey", null);
        if (filePath is null && string.IsNullOrWhiteSpace(MlKemPrivateKey))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(MlKemPrivateKeyPath) && !string.IsNullOrWhiteSpace(MlKemPrivateKey))
        {
            throw new InvalidOperationException("Set Backup:MlKemPrivateKeyPath or Backup:MlKemPrivateKey, not both.");
        }

        if (!MLKem.IsSupported)
        {
            throw new InvalidOperationException($"{setting} is set, but {MlKemKeys.NotSupportedMessage}");
        }

        try
        {
            return filePath is null ? MlKemKeys.ImportPrivateKey(MlKemPrivateKey) : MlKemKeys.ReadPrivateKey(filePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException($"{setting} is '{filePath}', but there is no such file.", ex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException($"{setting} is '{filePath}', but the file cannot be read: {ex.Message}", ex);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"{setting} is not usable: {ex.Message}", ex);
        }
    }
}

/// <summary>
/// NFR-09 (ADR 0087): in the manifest of a sealed backup, what it is sealed to: the KEM, the SHA-256 of the public key
/// (SubjectPublicKeyInfo), so a restore can say which private key it needs, and the backup's name as sealed, which every
/// file's envelope is bound to.
/// </summary>
public sealed record BackupSeal(string Kem, string PublicKeySha256, string Backup);

/// <summary>
/// DEP-09: what a backup holds, written next to it as <c>manifest.json</c>: the version of Nabu that made it, its last
/// migration, and a checksum of every file (<see cref="Checksums"/>; none in backups made before v1.0).
/// </summary>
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
    long FileBytes,
    BackupChecksums? Checksums = null,
    DateTime? AzurePointInTimeUtc = null,
    BackupSeal? Sealed = null)
{
    /// <summary>
    /// ADR 0086: the backup holds no database backups, because the databases are on Azure SQL, which keeps
    /// their backups itself (<see cref="AzurePointInTimeUtc"/> is set): they are restored with Azure's point-in-time
    /// restore to that time, then the files with <c>restore --files-only</c>.
    /// </summary>
    public bool DatabasesKeptByAzure => AzurePointInTimeUtc is not null;

    public const string FormatName = "nabu-backup";

    /// <summary>
    /// The newest version of the format this Nabu reads: 2. Version 1 only gains properties (older Nabu versions ignore
    /// the checksums); a sealed backup (<see cref="Sealed"/>) is version 2, so a Nabu that cannot open it refuses it.
    /// </summary>
    public const int CurrentVersion = SealedVersion;

    /// <summary>The version of a backup that is not sealed, which every Nabu since v0.5 reads.</summary>
    public const int PlainVersion = 1;

    /// <summary>The version of a sealed backup (ADR 0087).</summary>
    public const int SealedVersion = 2;

    public const string FileName = "manifest.json";
}

/// <summary>
/// DEP-09: the SHA-256 of every file of a backup, in lower-case hex, checked before a restore changes anything. Stored
/// files by their key (under <c>files/</c>); SQL Server's backup files by database name, worked out by SQL Server, which
/// is what reads them (null when it could not: the brief's checksum is then SQL Server's own, <c>WITH CHECKSUM</c>).
/// </summary>
public sealed record BackupChecksums(
    string Algorithm,
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyDictionary<string, string?> DatabaseBackups)
{
    public const string Sha256 = "SHA-256";
}

/// <summary>
/// DEP-09 (ADR 0051): <c>backup</c> and <c>restore</c>, run with the administrator's connection like <c>db provision</c>
/// and never by the running server. A backup is a folder: SQL Server's own backups of Nabu's database and its audit
/// database (copy-only, so they do not disturb a backup routine the database administrator already runs), every stored
/// file byte for byte (encrypted ones stay sealed), and a manifest. Restoring puts both databases and the files back,
/// with the server stopped, then provisions again so Nabu's login matches the restored databases on any server.
/// <para>
/// ADR 0086: Azure SQL cannot write a backup to a folder; it keeps point-in-time backups of its own instead. On
/// Azure a backup holds the files and the time to restore the databases to; <c>restore --files-only</c> puts the files
/// back after the databases were restored with Azure's point-in-time restore.
/// </para>
/// </summary>
public sealed partial class BackupService(
    IConfiguration configuration,
    IOptions<BackupOptions> backupOptions,
    IOptions<StorageOptions> storageOptions,
    LocalDiskBlobStore disk,
    AzureBlobStore azure,
    NabuDbContext db,
    SqlServerEngine engine,
    ILoggerFactory loggers,
    ILogger<BackupService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Writes a backup and returns its name (<c>nabu-yyyyMMdd-HHmmss</c>), and for a sealed backup (ADR 0087) the
    /// unsealed files it could not delete.
    /// </summary>
    public async Task<(string Name, BackupManifest Manifest, PlaintextLeftovers Leftovers)> BackupAsync(CancellationToken cancellationToken)
    {
        var (admin, main, audit) = Connections();

        // ADR 0087: a key that cannot be used stops the backup before anything is written.
        using var sealTo = backupOptions.Value.SealsBackups ? backupOptions.Value.LoadPublicKey() : null;
        var name = "nabu-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var folder = System.IO.Path.Combine(Root, name);
        Directory.CreateDirectory(folder);

        var databaseChecksums = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        DateTime? azurePointInTime = null;
        await using (var master = new SqlConnection(admin))
        {
            await master.OpenAsync(cancellationToken);
            if (SqlServerEngine.KeepsItsOwnBackups(await engine.DetectAsync(master, cancellationToken)))
            {
                // ADR 0086: Azure keeps the databases' backups. The time is taken before the files are copied,
                // so the databases restored to it refer to no file the backup lacks.
                azurePointInTime = DateTime.UtcNow;
                LogAzureDatabases(main, audit, azurePointInTime.Value);
            }
            else
            {
                foreach (var database in new[] { main, audit })
                {
                    LogBackingUp(database);
                    await ExecuteAsync(master, $"BACKUP DATABASE {Quote(database)} TO DISK = @file WITH COPY_ONLY, INIT, FORMAT, CHECKSUM", cancellationToken, ("@file", SqlServerFile(name, database)));
                    databaseChecksums[database] = await DatabaseBackupSha256Async(master, SqlServerFile(name, database), cancellationToken);
                }
            }
        }

        var fileChecksums = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var (files, bytes) = await CopyFilesOutAsync(System.IO.Path.Combine(folder, "files"), fileChecksums, cancellationToken);
        var lastMigration = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).LastOrDefault() ?? string.Empty;
        var storage = storageOptions.Value;
        var manifest = new BackupManifest(
            BackupManifest.FormatName,
            BackupManifest.PlainVersion,
            AppVersion,
            DateTime.UtcNow,
            lastMigration,
            main,
            audit,
            storage.IsAzureBlob ? StorageOptions.AzureBlobProvider : StorageOptions.LocalDiskProvider,
            storage.Encryption.Enabled,
            files,
            bytes,
            new BackupChecksums(BackupChecksums.Sha256, fileChecksums, databaseChecksums),
            azurePointInTime);
        var leftovers = new PlaintextLeftovers([], []);
        if (sealTo is not null)
        {
            var databases = azurePointInTime is null ? new[] { main, audit } : [];
            leftovers = await SealAsync(sealTo, admin, name, folder, databases, cancellationToken);
            manifest = manifest with
            {
                Version = BackupManifest.SealedVersion,
                Sealed = new BackupSeal(PostQuantumEnvelope.Algorithm.Name, MlKemKeys.PublicKeySha256(sealTo), name),
            };
        }

        await File.WriteAllTextAsync(System.IO.Path.Combine(folder, BackupManifest.FileName), JsonSerializer.Serialize(manifest, Json), cancellationToken);
        LogDone(name, files);
        return (name, manifest, leftovers);
    }

    /// <summary>
    /// ADR 0087: seals the backup's files and SQL Server's backups beside its folder to <paramref name="key"/>, each
    /// bound to its name, removing the plaintext. SQL Server's backups are removed through SQL Server when this process
    /// may not delete them (in Docker the backup volume is sticky, and they are SQL Server's).
    /// </summary>
    private async Task<PlaintextLeftovers> SealAsync(MLKem key, string admin, string name, string folder, string[] databases, CancellationToken cancellationToken)
    {
        var sealedFiles = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => new BackupSealedFile(path, name + "/" + System.IO.Path.GetRelativePath(folder, path).Replace(System.IO.Path.DirectorySeparatorChar, '/')))
            .ToList();
        var sqlServerFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var database in databases)
        {
            var local = LocalDatabaseBackup(name, database);
            sqlServerFiles[local] = SqlServerFile(name, database);
            sealedFiles.Add(new BackupSealedFile(local, System.IO.Path.GetFileName(local)));
        }

        Task RemoveOtherwise(string path, CancellationToken ct) => DeleteThroughSqlServerAsync(admin, sqlServerFiles, path, ct);
        string? problem = null;
        if (sqlServerFiles.FirstOrDefault(file => !File.Exists(file.Key)) is { Key: not null } missing)
        {
            problem = $"{missing.Key} is not there to seal (SQL Server wrote {missing.Value}). Backup:Path and Backup:SqlServerPath " +
                "must be the same folder, as Nabu and as SQL Server see it.";
        }
        else if (sqlServerFiles.Keys.FirstOrDefault(path => !CanRead(path)) is { } unreadable)
        {
            problem = $"Nabu cannot read SQL Server's backup {unreadable} to seal it. In Docker Compose the tools service needs " +
                "group_add: [\"10001\"] (SQL Server's group) to read SQL Server's backups: see deploy/docker-compose.yml. Elsewhere, " +
                "let the user Nabu runs as read the files SQL Server writes in Backup:Path.";
        }

        if (problem is not null)
        {
            // Nothing is sealed yet: the backup is removed rather than kept unsealed, SQL Server's files by SQL Server.
            foreach (var path in sqlServerFiles.Keys.Where(path => !File.Exists(path)))
            {
                await RemoveOtherwise(path, cancellationToken);
            }

            var leftovers = await BackupSealing.RemovePlaintextAsync(sqlServerFiles.Keys, RemoveOtherwise, cancellationToken);
            Directory.Delete(folder, recursive: true);
            throw new InvalidOperationException(
                $"Backup:MlKemPublicKeyPath is set, so the database backups are sealed too, but {problem} The backup was removed." +
                (leftovers.Any ? $" Delete what is left of it: {string.Join(", ", leftovers.Emptied.Concat(leftovers.Left))}." : string.Empty));
        }

        var result = await BackupSealing.SealAsync(key, sealedFiles, RemoveOtherwise, cancellationToken);
        LogSealed(name, sealedFiles.Count, MlKemKeys.PublicKeySha256(key));
        return result;
    }

    private static bool CanRead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Asks SQL Server to delete one of its backup files (<c>xp_delete_file</c>, which deletes only SQL Server backups).
    /// A failure is logged: the caller then empties the file instead.
    /// </summary>
    private async Task DeleteThroughSqlServerAsync(string admin, Dictionary<string, string> sqlServerFiles, string path, CancellationToken cancellationToken)
    {
        if (!sqlServerFiles.TryGetValue(path, out var file))
        {
            return;
        }

        try
        {
            await using var master = new SqlConnection(admin);
            await master.OpenAsync(cancellationToken);
            await ExecuteAsync(master, "EXEC master.sys.xp_delete_file 0, @file", cancellationToken, ("@file", file));
        }
        catch (SqlException ex)
        {
            LogNotDeleted(file, ex.Message);
        }
    }

    /// <summary>A database's backup file as this process sees it: beside the backup's folder.</summary>
    private string LocalDatabaseBackup(string name, string database) => System.IO.Path.Combine(Root, name + "-" + database + ".bak");

    /// <summary>
    /// Restores the backup <paramref name="name"/>: both databases (replaced), then provisioning, then the files. The
    /// server must be stopped. Refuses a backup made by a newer Nabu, whose database this version does not know, and,
    /// before changing anything, a backup whose files do not match its manifest's checksums (DEP-09) or whose database
    /// backups SQL Server finds damaged (<c>RESTORE VERIFYONLY ... WITH CHECKSUM</c>).
    /// <para>
    /// ADR 0086: with <c>filesOnly</c>, the databases are left as they are and only the files are
    /// checked and put back (after provisioning). That is the only way on Azure SQL, and for a backup made there: the
    /// databases are restored first with Azure's point-in-time restore, to <see cref="BackupManifest.AzurePointInTimeUtc"/>.
    /// </para>
    /// </summary>
    public Task<BackupManifest> RestoreAsync(string name, CancellationToken cancellationToken) => RestoreAsync(name, filesOnly: false, null, cancellationToken);

    /// <inheritdoc cref="RestoreAsync(string, CancellationToken)"/>
    public Task<BackupManifest> RestoreAsync(string name, bool filesOnly, CancellationToken cancellationToken) => RestoreAsync(name, filesOnly, null, cancellationToken);

    /// <summary>
    /// As <see cref="RestoreAsync(string, CancellationToken)"/>. ADR 0087: a sealed backup is opened first with the
    /// private key at <paramref name="mlKemPrivateKeyPath"/> (or <c>Backup:MlKemPrivateKeyPath</c> or
    /// <c>Backup:MlKemPrivateKey</c>): every file must open, or nothing is restored. The plaintext copies are removed
    /// again when the restore ends, whether it worked or not.
    /// </summary>
    public async Task<BackupManifest> RestoreAsync(string name, bool filesOnly, string? mlKemPrivateKeyPath, CancellationToken cancellationToken)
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
        if (manifest.Format != BackupManifest.FormatName || manifest.Version > BackupManifest.CurrentVersion
            || (manifest.Sealed is { } seal && seal.Kem != PostQuantumEnvelope.Algorithm.Name))
        {
            throw new InvalidOperationException("This is not a Nabu backup this version can read.");
        }

        var known = db.Database.GetMigrations().ToList();
        if (manifest.LastMigration.Length > 0 && !known.Contains(manifest.LastMigration))
        {
            throw new InvalidOperationException($"The backup was made by Nabu {manifest.AppVersion}, which is newer than this one ({AppVersion}): restore it with that version or a newer one.");
        }

        var (admin, main, audit) = Connections();
        using var privateKey = manifest.Sealed is { } sealedTo ? OpenKey(name, sealedTo, mlKemPrivateKeyPath) : null;
        var sqlServerFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        Task RemoveOtherwise(string path, CancellationToken ct) => DeleteThroughSqlServerAsync(admin, sqlServerFiles, path, ct);
        IReadOnlyList<string> opened = [];
        try
        {
            await using (var master = new SqlConnection(admin))
            {
                await master.OpenAsync(cancellationToken);
                var azure = SqlServerEngine.KeepsItsOwnBackups(await engine.DetectAsync(master, cancellationToken));
                if (!filesOnly && (azure || manifest.DatabasesKeptByAzure))
                {
                    throw new InvalidOperationException(AzureRestoreSteps(name, manifest, main, audit, azure));
                }

                if (privateKey is not null)
                {
                    // ADR 0087: every sealed file is opened first; one that does not open, and nothing is restored.
                    var result = await BackupSealing.OpenAsync(privateKey, SealedFiles(name, folder, manifest, filesOnly, sqlServerFiles), RemoveOtherwise, cancellationToken);
                    if (result.Problems.Count > 0)
                    {
                        LogNotOpened(name, result.Problems.Count);
                        throw new InvalidOperationException(
                            $"Backup {name} is sealed, and not every file opens with this key, so nothing was restored:{Environment.NewLine}" +
                            string.Join(Environment.NewLine, result.Problems.Take(10).Select(p => "- " + p)) +
                            (result.Problems.Count > 10 ? $"{Environment.NewLine}- and {result.Problems.Count - 10} more" : string.Empty) +
                            $"{Environment.NewLine}Restore another backup, or copy this one again from where you keep its copies.");
                    }

                    opened = result.Written;
                }

                // DEP-09: everything is checked before anything is changed.
                var problems = await VerifyFilesAsync(folder, manifest, cancellationToken);
                foreach (var database in filesOnly ? [] : new[] { manifest.Database, manifest.AuditDatabase })
                {
                    problems.AddRange(await VerifyDatabaseBackupAsync(master, database, SqlServerFile(name, database), manifest.Checksums, cancellationToken));
                }

                if (problems.Count > 0)
                {
                    LogRefused(name, problems.Count);
                    throw new InvalidOperationException(
                        $"Backup {name} does not match its manifest, so nothing was restored:{Environment.NewLine}" +
                        string.Join(Environment.NewLine, problems.Take(10).Select(p => "- " + p)) +
                        (problems.Count > 10 ? $"{Environment.NewLine}- and {problems.Count - 10} more" : string.Empty) +
                        $"{Environment.NewLine}Restore another backup, or copy this one again from where you keep its copies.");
                }

                if (!filesOnly)
                {
                    await RestoreDatabaseAsync(master, main, SqlServerFile(name, manifest.Database), cancellationToken);
                    await RestoreDatabaseAsync(master, audit, SqlServerFile(name, manifest.AuditDatabase), cancellationToken);
                }
            }

            // The restored databases' users may belong to another server's login: provisioning links them again.
            await new DatabaseProvisioner(loggers.CreateLogger<DatabaseProvisioner>(), engine).ProvisionAsync(configuration, cancellationToken);
            await CopyFilesInAsync(System.IO.Path.Combine(folder, "files"), manifest.Checksums?.Files.Keys, cancellationToken);
            LogRestored(name);
            return manifest;
        }
        finally
        {
            if (opened.Count > 0)
            {
                // Not cancelled with the restore: the plaintext copies go in any case.
                var leftovers = await BackupSealing.RemovePlaintextAsync(opened, RemoveOtherwise, CancellationToken.None);
                foreach (var path in leftovers.Emptied.Concat(leftovers.Left))
                {
                    LogPlaintextLeft(path);
                }
            }
        }
    }

    /// <summary>ADR 0087: the private key that opens a sealed backup, checked against the key it was sealed to.</summary>
    private MLKem OpenKey(string name, BackupSeal seal, string? path)
    {
        var key = backupOptions.Value.LoadPrivateKey(path) ?? throw new InvalidOperationException(
            $"Backup {name} is sealed with {seal.Kem} (ADR 0087) to the public key with SHA-256 {seal.PublicKeySha256}. Give its " +
            "private key: restore ... --ml-kem-private-key <file>, or set Backup:MlKemPrivateKeyPath. Nothing was restored.");
        var actual = MlKemKeys.PublicKeySha256(key);
        if (!string.Equals(actual, seal.PublicKeySha256, StringComparison.OrdinalIgnoreCase))
        {
            key.Dispose();
            throw new InvalidOperationException(
                $"Backup {name} is sealed to the ML-KEM public key with SHA-256 {seal.PublicKeySha256}, but the private key given " +
                $"belongs to the public key with SHA-256 {actual}. Give the private key it was sealed to. Nothing was restored.");
        }

        return key;
    }

    /// <summary>
    /// ADR 0087: the files of a sealed backup a restore needs: those its manifest lists, and the database backups unless
    /// only the files are restored. Each is bound to its name in the backup as it was sealed.
    /// </summary>
    private List<BackupSealedFile> SealedFiles(string name, string folder, BackupManifest manifest, bool filesOnly, Dictionary<string, string> sqlServerFiles)
    {
        var seal = manifest.Sealed!;
        var files = (manifest.Checksums?.Files.Keys ?? [])
            .Where(Nabu.Core.Storage.BlobKeys.IsValid)
            .Select(key => new BackupSealedFile(
                System.IO.Path.Combine(folder, "files", key.Replace('/', System.IO.Path.DirectorySeparatorChar)), seal.Backup + "/files/" + key))
            .ToList();
        foreach (var database in filesOnly || manifest.DatabasesKeptByAzure ? [] : new[] { manifest.Database, manifest.AuditDatabase })
        {
            var local = LocalDatabaseBackup(name, database);
            sqlServerFiles[local] = SqlServerFile(name, database);
            files.Add(new BackupSealedFile(local, seal.Backup + "-" + database + ".bak"));
        }

        return files;
    }

    /// <summary>
    /// DEP-09: the backup's stored files against the manifest: each listed file is there with its SHA-256. A backup made
    /// before checksums (v0.5) is checked by the number of files and their size, which is all its manifest says.
    /// </summary>
    private static async Task<List<string>> VerifyFilesAsync(string folder, BackupManifest manifest, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var root = System.IO.Path.Combine(folder, "files");
        if (manifest.Checksums is not { } checksums)
        {
            var present = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList() : [];
            if (present.Count != manifest.Files || present.Sum(f => f.Length) != manifest.FileBytes)
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture, $"files/: {present.Count} files of {present.Sum(f => f.Length):N0} bytes, where the manifest says {manifest.Files} of {manifest.FileBytes:N0}"));
            }

            return problems;
        }

        if (!string.Equals(checksums.Algorithm, BackupChecksums.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"the manifest's checksums are {checksums.Algorithm}, which this version cannot check");
            return problems;
        }

        if (checksums.Files.Count != manifest.Files)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"the manifest lists {checksums.Files.Count} files but says it holds {manifest.Files}"));
        }

        foreach (var (key, expected) in checksums.Files)
        {
            var path = Nabu.Core.Storage.BlobKeys.IsValid(key) ? System.IO.Path.Combine(root, key.Replace('/', System.IO.Path.DirectorySeparatorChar)) : null;
            if (path is null)
            {
                problems.Add($"files/{key}: not a name Nabu stores files under");
            }
            else if (!File.Exists(path))
            {
                problems.Add($"files/{key}: missing");
            }
            else
            {
                await using var stream = File.OpenRead(path);
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"files/{key}: changed (SHA-256 {actual}, the manifest says {expected})");
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// DEP-09: a database's backup file against the manifest's SHA-256, worked out by SQL Server, then SQL Server's own
    /// check of the backup and its page checksums.
    /// </summary>
    private async Task<List<string>> VerifyDatabaseBackupAsync(SqlConnection master, string database, string file, BackupChecksums? checksums, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        if (checksums?.DatabaseBackups.GetValueOrDefault(database) is { } expected)
        {
            var actual = await DatabaseBackupSha256Async(master, file, cancellationToken);
            if (actual is null)
            {
                problems.Add($"the backup of database {database} ({file}): SQL Server cannot read it");
                return problems;
            }

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"the backup of database {database} ({file}): changed (SHA-256 {actual}, the manifest says {expected})");
                return problems;
            }
        }

        try
        {
            await ExecuteAsync(master, "RESTORE VERIFYONLY FROM DISK = @file WITH CHECKSUM", cancellationToken, ("@file", file));
        }
        catch (SqlException ex)
        {
            problems.Add($"the backup of database {database} ({file}): SQL Server finds it missing or damaged: {ex.Message}");
        }

        return problems;
    }

    /// <summary>
    /// The SHA-256 of a database backup file, worked out by SQL Server, which writes and reads it (Nabu may not be able
    /// to: in Docker, SQL Server's files are its own). Null when SQL Server cannot: a file over 2 GB, say. That backup
    /// is then checked by SQL Server's own checksums only.
    /// </summary>
    private async Task<string?> DatabaseBackupSha256Async(SqlConnection master, string file, CancellationToken cancellationToken)
    {
        // OPENROWSET(BULK) takes a literal file name, not a parameter: the name is quoted as a literal.
        var literal = "N'" + file.Replace("'", "''", StringComparison.Ordinal) + "'";
        await using var command = new SqlCommand(
            $"SELECT HASHBYTES('SHA2_256', [BulkColumn]) FROM OPENROWSET(BULK {literal}, SINGLE_BLOB) AS [backup]", master)
        { CommandTimeout = 0 };
        try
        {
            return await command.ExecuteScalarAsync(cancellationToken) is byte[] hash ? Convert.ToHexStringLower(hash) : null;
        }
        catch (SqlException ex)
        {
            LogNoDatabaseChecksum(file, ex.Message);
            return null;
        }
    }

    private string Root => System.IO.Path.GetFullPath(backupOptions.Value.Path);

    /// <summary>ADR 0086: what to do instead of a full restore when the databases are Azure SQL's.</summary>
    private static string AzureRestoreSteps(string name, BackupManifest manifest, string main, string audit, bool azureTarget)
    {
        var when = manifest.AzurePointInTimeUtc is { } time
            ? time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : manifest.CreatedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var why = manifest.DatabasesKeptByAzure
            ? $"Backup {name} holds no databases: they are on Azure SQL, which keeps their backups itself."
            : $"Backup {name} holds SQL Server backups of the databases, which {(azureTarget ? "this Azure SQL server" : "Azure SQL")} cannot restore.";
        return why + Environment.NewLine
            + (manifest.DatabasesKeptByAzure
                ? $"1. Restore {main} and {audit} with Azure's point-in-time restore to {when} (Azure portal, or \"az sql db restore --time {when} ...\" for each, then rename the restored databases to {main} and {audit})."
                : $"1. Move the databases to Azure SQL another way (for example a BACPAC export and import), or restore this backup on SQL Server instead.")
            + Environment.NewLine
            + $"2. Then put the files back, with the server stopped: restore {name} --files-only --yes. See docs/backup.md (Azure SQL).";
    }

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

    /// <summary>Copies every stored file into <paramref name="folder"/>, with the SHA-256 of what was written (DEP-09).</summary>
    private async Task<(int Files, long Bytes)> CopyFilesOutAsync(string folder, SortedDictionary<string, string> checksums, CancellationToken cancellationToken)
    {
        var raw = Raw;
        int files = 0;
        long bytes = 0;
        var buffer = new byte[81920];
        await foreach (var item in raw.Items.WithCancellation(cancellationToken))
        {
            await using var source = await raw.Store.OpenReadAsync(item.Key, cancellationToken);
            if (source is null)
            {
                continue;
            }

            var path = System.IO.Path.Combine(folder, item.Key.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var target = File.Create(path))
            {
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                bytes += target.Length;
            }

            checksums[item.Key] = Convert.ToHexStringLower(hash.GetHashAndReset());
            files++;
        }

        return (files, bytes);
    }

    /// <summary>
    /// Puts the backup's files back: those its manifest lists, once checked, or every file in a backup made before
    /// checksums.
    /// </summary>
    private async Task CopyFilesInAsync(string folder, IEnumerable<string>? listed, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        var store = Raw.Store;
        var keys = listed?.ToList() ?? [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => System.IO.Path.GetRelativePath(folder, path).Replace(System.IO.Path.DirectorySeparatorChar, '/'))];
        foreach (var key in keys)
        {
            if (!Nabu.Core.Storage.BlobKeys.IsValid(key))
            {
                continue;
            }

            await using var source = File.OpenRead(System.IO.Path.Combine(folder, key.Replace('/', System.IO.Path.DirectorySeparatorChar)));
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Databases {Database} and {AuditDatabase} are on Azure SQL, which keeps their backups: this backup holds the files, and the point in time {PointInTime:u} to restore the databases to.")]
    private partial void LogAzureDatabases(string database, string auditDatabase, DateTime pointInTime);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {Name} written, with {Files} files.")]
    private partial void LogDone(string name, int files);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {Name} restored.")]
    private partial void LogRestored(string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup {Name} does not match its manifest ({Problems} problems): nothing was restored.")]
    private partial void LogRefused(string name, int problems);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {Name} sealed: {Files} files, to the ML-KEM public key with SHA-256 {PublicKeySha256}.")]
    private partial void LogSealed(string name, int files, string publicKeySha256);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup {Name} is sealed, and {Problems} of its files do not open with the key given: nothing was restored.")]
    private partial void LogNotOpened(string name, int problems);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SQL Server did not delete {File}: {Reason}")]
    private partial void LogNotDeleted(string file, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The unsealed copy {Path} could not be deleted after the restore: delete it.")]
    private partial void LogPlaintextLeft(string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SQL Server could not work out the SHA-256 of {File} ({Reason}); its own checksums will check it.")]
    private partial void LogNoDatabaseChecksum(string file, string reason);
}
