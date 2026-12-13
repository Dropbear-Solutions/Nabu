using System.Security.Cryptography;
using System.Text;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Data;

/// <summary>
/// DEP-09, NFR-09 (ADR 0087): a backup sealed to an ML-KEM-768 public key (<c>Backup:MlKemPublicKeyPath</c>). Each file
/// becomes <c>&lt;file&gt;.npqe</c>, a chunked <see cref="PostQuantumEnvelope"/> with no additional key (the public key
/// alone seals it, so the server never holds the private key), the purpose <see cref="Purpose"/>, and the file's name
/// in the backup as associated data, so no sealed file opens in another's place. The plaintext is removed once its
/// sealed copy is written. Opening writes the plaintext back beside the sealed files, for the restore to read and then
/// remove.
/// </summary>
public static class BackupSealing
{
    /// <summary>The envelope's purpose: a sealed backup file opens for nothing else.</summary>
    public const string Purpose = "nabu-backup-file/1";

    /// <summary>Added to a file's name when it is sealed.</summary>
    public const string Extension = ".npqe";

    /// <summary>1 MiB chunks: 16 bytes of tag each, and never more than a chunk in memory.</summary>
    public const int ChunkSize = 1024 * 1024;

    /// <summary>
    /// Seals each file in turn into <c>&lt;file&gt;.npqe</c>, then removes the plaintext (see <see cref="RemovePlaintextAsync"/>).
    /// A file that cannot be read or written throws, leaving the files before it sealed.
    /// </summary>
    public static async Task<PlaintextLeftovers> SealAsync(
        MLKem publicKey, IReadOnlyList<BackupSealedFile> files, Func<string, CancellationToken, Task> removeOtherwise, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(removeOtherwise);
        var emptied = new List<string>();
        var left = new List<string>();
        foreach (var file in files)
        {
            var sealedPath = file.Path + Extension;
            var partial = sealedPath + ".partial";
            try
            {
                await using (var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                {
                    await PostQuantumEnvelope.SealAsync(publicKey, source, target, Context(file.BoundName), ChunkSize, cancellationToken);
                }

                File.Move(partial, sealedPath, overwrite: true);
            }
            catch
            {
                File.Delete(partial);
                throw;
            }

            await RemoveAsync(file.Path, removeOtherwise, emptied, left, cancellationToken);
        }

        return new PlaintextLeftovers(emptied, left);
    }

    /// <summary>
    /// Opens every file's <c>&lt;file&gt;.npqe</c> into the file's own path. Each must be there and open with
    /// <paramref name="privateKey"/>; if any does not, every plaintext written is removed again and the problems are
    /// returned (nothing else is changed). Plaintext copies are readable by everyone (0644 on Linux and macOS), as SQL
    /// Server, another user, reads the database backups: they live only until the restore ends.
    /// </summary>
    public static async Task<BackupOpenResult> OpenAsync(
        MLKem privateKey, IReadOnlyList<BackupSealedFile> files, Func<string, CancellationToken, Task> removeOtherwise, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(removeOtherwise);
        var written = new List<string>();
        var problems = new List<string>();
        foreach (var file in files)
        {
            var sealedPath = file.Path + Extension;
            if (!File.Exists(sealedPath))
            {
                problems.Add($"{file.BoundName}{Extension}: missing");
                continue;
            }

            written.Add(file.Path);
            try
            {
                await using var source = new FileStream(sealedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);

                // Create, not CreateNew: a copy left by a restore that was cut short is replaced.
                await using var target = new FileStream(file.Path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                ReadableByEveryone(file.Path);
                await PostQuantumEnvelope.OpenAsync(privateKey, source, target, Context(file.BoundName), cancellationToken);
            }
            catch (CryptographicException)
            {
                problems.Add($"{file.BoundName}{Extension}: does not open with this key: it was changed, put in another file's place, or sealed to another key");
            }
        }

        if (problems.Count > 0)
        {
            await RemovePlaintextAsync(written, removeOtherwise, cancellationToken);
            written.Clear();
        }

        return new BackupOpenResult(written, problems);
    }

    /// <summary>
    /// Removes plaintext files: deleted where this process may; otherwise <paramref name="removeOtherwise"/> is asked
    /// (SQL Server deletes the database backups it owns, which the sticky Docker volume stops this process deleting);
    /// a file still there after that is emptied to 0 bytes; one that cannot even be emptied is left, and reported.
    /// </summary>
    public static async Task<PlaintextLeftovers> RemovePlaintextAsync(
        IEnumerable<string> paths, Func<string, CancellationToken, Task> removeOtherwise, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(removeOtherwise);
        var emptied = new List<string>();
        var left = new List<string>();
        foreach (var path in paths)
        {
            await RemoveAsync(path, removeOtherwise, emptied, left, cancellationToken);
        }

        return new PlaintextLeftovers(emptied, left);
    }

    /// <summary>What an envelope of a backup file is bound to: the purpose and the file's name in the backup.</summary>
    public static PostQuantumEnvelopeContext Context(string boundName) =>
        new(Purpose) { AssociatedData = Encoding.UTF8.GetBytes(boundName) };

    private static async Task RemoveAsync(string path, Func<string, CancellationToken, Task> removeOtherwise, List<string> emptied, List<string> left, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
            return;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Another user's file in a sticky folder: its owner may delete it.
        }

        await removeOtherwise(path, cancellationToken);
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            await using (new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.None))
            {
            }

            emptied.Add(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            left.Add(path);
        }
    }

    private static void ReadableByEveryone(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        catch (UnauthorizedAccessException)
        {
            // Another user's file (SQL Server's, left by an earlier run): it keeps its own permissions, which let SQL Server read it.
        }
    }
}

/// <summary>A file of a sealed backup: where its plaintext goes, and the name its envelope is bound to.</summary>
public sealed record BackupSealedFile(string Path, string BoundName);

/// <summary>Plaintext that could not be deleted: <see cref="Emptied"/> to 0 bytes, or <see cref="Left"/> as it was.</summary>
public sealed record PlaintextLeftovers(IReadOnlyList<string> Emptied, IReadOnlyList<string> Left)
{
    public bool Any => Emptied.Count > 0 || Left.Count > 0;
}

/// <summary>The plaintext files an opening wrote, or, when any file did not open, why (and nothing written).</summary>
public sealed record BackupOpenResult(IReadOnlyList<string> Written, IReadOnlyList<string> Problems);
