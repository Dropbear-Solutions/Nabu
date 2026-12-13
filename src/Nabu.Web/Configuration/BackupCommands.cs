using Microsoft.Data.SqlClient;
using Nabu.Infrastructure.Data;

namespace Nabu.Web.Configuration;

/// <summary>
/// DEP-09 (ADR 0051): <c>dotnet Nabu.Web.dll backup</c> writes a backup (both databases and every stored file) to the
/// backup folder; <c>dotnet Nabu.Web.dll restore nabu-20261207-120000 --yes</c> puts one back, with the server
/// stopped. Both need the administrator's connection (<c>ConnectionStrings:Admin</c>), as <c>db provision</c> does;
/// Docker Compose runs them in the <c>tools</c> service (see docs/backup.md). ADR 0086: on Azure SQL a backup
/// holds the files and the time to restore the databases to, and <c>restore ... --files-only --yes</c> puts the files back.
/// ADR 0087: with <c>Backup:MlKemPublicKeyPath</c> set, a backup is sealed to that ML-KEM public key, and
/// <c>restore ... --ml-kem-private-key &lt;file&gt;</c> opens it.
/// </summary>
public static class BackupCommands
{
    public const int Done = 0;
    public const int Failed = 1;
    public const int Usage = 2;

    public static async Task<int> BackupAsync(IServiceProvider services, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(output);
        await using var scope = services.CreateAsyncScope();
        try
        {
            var (name, manifest, leftovers) = await scope.ServiceProvider.GetRequiredService<BackupService>().BackupAsync(CancellationToken.None);
            var keyOption = manifest.Sealed is null ? string.Empty : " --ml-kem-private-key <private key file>";
            if (manifest.AzurePointInTimeUtc is { } pointInTime)
            {
                // ADR 0086: Azure SQL keeps the databases' backups; this one holds the files and when to restore them to.
                await output.WriteLineAsync($"Backup {name} written: {manifest.Files} files ({manifest.FileBytes:N0} bytes). The databases are on Azure SQL, which keeps their backups itself.");
                await WriteSealAsync(manifest, output);
                await output.WriteLineAsync($"To restore it: restore {manifest.Database} and {manifest.AuditDatabase} with Azure's point-in-time restore to {pointInTime:yyyy-MM-dd'T'HH:mm:ss'Z'}, then: restore {name} --files-only{keyOption} --yes (docs/backup.md).");
                return await WriteLeftoversAsync(leftovers, output);
            }

            await output.WriteLineAsync($"Backup {name} written: databases {manifest.Database} and {manifest.AuditDatabase}, and {manifest.Files} files ({manifest.FileBytes:N0} bytes).");
            if (manifest.Checksums?.DatabaseBackups.Where(d => d.Value is null).Select(d => d.Key).ToList() is { Count: > 0 } unhashed)
            {
                await output.WriteLineAsync($"SQL Server could not work out the SHA-256 of the backup of {string.Join(" and ", unhashed)} (see the log): a restore checks it with SQL Server's own checksums only.");
            }

            await output.WriteLineAsync("The manifest holds the SHA-256 of every file; a restore checks them all before it changes anything.");
            await WriteSealAsync(manifest, output);
            await output.WriteLineAsync($"Restore it with: restore {name}{keyOption} --yes");
            return await WriteLeftoversAsync(leftovers, output);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException or IOException)
        {
            await output.WriteLineAsync("The backup failed: " + ex.Message);
            return Failed;
        }
    }

    public static async Task<int> RestoreAsync(IServiceProvider services, string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var name = args.Length >= 2 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
        var filesOnly = args.Contains("--files-only");
        var keyIndex = Array.IndexOf(args, "--ml-kem-private-key");
        var keyPath = keyIndex >= 0 && keyIndex + 1 < args.Length && !args[keyIndex + 1].StartsWith("--", StringComparison.Ordinal) ? args[keyIndex + 1] : null;
        if (name is null || !args.Contains("--yes") || (keyIndex >= 0 && keyPath is null))
        {
            await output.WriteLineAsync("Usage: restore <backup name> [--files-only] [--ml-kem-private-key <file>] --yes");
            await output.WriteLineAsync("Restoring replaces both databases and puts the backup's files back: stop the server first. --yes confirms it.");
            await output.WriteLineAsync("--files-only leaves the databases as they are and puts back only the files: on Azure SQL, after restoring the databases with Azure's point-in-time restore.");
            await output.WriteLineAsync("--ml-kem-private-key opens a backup sealed to an ML-KEM public key (Backup:MlKemPublicKeyPath), with its private key.");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        try
        {
            var manifest = await scope.ServiceProvider.GetRequiredService<BackupService>().RestoreAsync(name, filesOnly, keyPath, CancellationToken.None);
            if (filesOnly)
            {
                await output.WriteLineAsync($"Backup {name}'s {manifest.Files} files match its manifest and are back; the databases were left as they are. Start the server: it applies any newer migrations as it starts.");
                return Done;
            }

            await output.WriteLineAsync(manifest.Checksums is null
                ? $"Backup {name} was made before backups had checksums: its files were checked by number and size, and its databases by SQL Server."
                : $"Backup {name} matches its manifest: {manifest.Files} files and both databases checked.");
            await output.WriteLineAsync($"Backup {name} (Nabu {manifest.AppVersion}, {manifest.CreatedUtc:u}) restored. Start the server: it applies any newer migrations as it starts.");
            return Done;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException or IOException)
        {
            await output.WriteLineAsync("The restore failed: " + ex.Message);
            return Failed;
        }
    }

    /// <summary>ADR 0087: which key a sealed backup needs.</summary>
    private static async Task WriteSealAsync(BackupManifest manifest, TextWriter output)
    {
        if (manifest.Sealed is { } seal)
        {
            await output.WriteLineAsync($"It is sealed with {seal.Kem} to the public key with SHA-256 {seal.PublicKeySha256}: only its private key restores it.");
        }
    }

    /// <summary>
    /// ADR 0087: unsealed files a sealed backup could not delete. One emptied is a warning; one left whole fails the
    /// command, as the backup is then not only sealed.
    /// </summary>
    private static async Task<int> WriteLeftoversAsync(PlaintextLeftovers leftovers, TextWriter output)
    {
        foreach (var path in leftovers.Emptied)
        {
            await output.WriteLineAsync($"Warning: {path} could not be deleted once it was sealed, so it was emptied (0 bytes): delete it.");
        }

        foreach (var path in leftovers.Left)
        {
            await output.WriteLineAsync($"Warning: {path} could not be deleted or emptied once it was sealed, so it is still there unsealed: delete it yourself.");
        }

        return leftovers.Left.Count > 0 ? Failed : Done;
    }
}
