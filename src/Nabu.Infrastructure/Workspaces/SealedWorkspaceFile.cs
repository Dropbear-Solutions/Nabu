using System.IO.Pipelines;
using System.Security.Cryptography;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>
/// EXP-08, NFR-09 (ADR 0087): a workspace file sealed to an ML-KEM-768 public key: the whole zip in one chunked
/// <see cref="PostQuantumEnvelope"/> ("NPQE"), with no additional key (the public key alone seals it) and the purpose
/// <see cref="Purpose"/>. It is bound to nothing else, so it may be renamed. The zip is sealed as it is written and
/// never reaches the disk unsealed; opening writes it to a temporary file that only this user can read and that is
/// deleted when closed.
/// </summary>
public static class SealedWorkspaceFile
{
    /// <summary>The envelope's purpose: a sealed workspace file opens for nothing else.</summary>
    public const string Purpose = "nabu-workspace-file/1";

    private const int ChunkSize = 1024 * 1024;

    private static PostQuantumEnvelopeContext Context => new(Purpose);

    /// <summary>
    /// Runs <paramref name="write"/> with a stream whose bytes are sealed to <paramref name="publicKey"/> on their way to
    /// <paramref name="destination"/>. The stream cannot seek.
    /// </summary>
    public static async Task<T> SealAsync<T>(MLKem publicKey, Stream destination, Func<Stream, Task<T>> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(write);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 4 * ChunkSize, resumeWriterThreshold: 2 * ChunkSize));
        var sealing = Task.Run(
            async () =>
            {
                await using var reader = pipe.Reader.AsStream();
                await PostQuantumEnvelope.SealAsync(publicKey, reader, destination, Context, ChunkSize, cancellationToken);
            },
            cancellationToken);
        T result;
        try
        {
            await using (var writer = pipe.Writer.AsStream())
            {
                result = await write(writer);
            }
        }
        catch (Exception ex)
        {
            // The sealing stops too, and its own failure (if any) is not the one that matters.
            await pipe.Writer.CompleteAsync(ex);
            try
            {
                await sealing;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Reported by the exception being rethrown.
            }

            throw;
        }

        await sealing;
        return result;
    }

    /// <summary>Whether <paramref name="file"/> starts like a sealed file. Leaves its position where it was.</summary>
    public static bool IsSealed(Stream file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var start = file.Position;
        Span<byte> magic = stackalloc byte[PostQuantumEnvelope.MagicSize];
        var read = file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        file.Position = start;
        return read == magic.Length && PostQuantumEnvelope.StartsLikeEnvelope(magic);
    }

    /// <summary>
    /// Opens a sealed workspace file into a temporary file and returns it at its start; the temporary file is deleted
    /// when the stream is disposed. Throws an <see cref="InvalidOperationException"/> when the key does not open it.
    /// </summary>
    public static async Task<Stream> OpenAsync(MLKem privateKey, Stream file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(file);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var plaintext = new FileStream(Path.Combine(Path.GetTempPath(), "nabu-workspace-" + Guid.NewGuid().ToString("N") + ".zip"), options);
        try
        {
            await PostQuantumEnvelope.OpenAsync(privateKey, file, plaintext, Context, cancellationToken);
            plaintext.Position = 0;
            return plaintext;
        }
        catch (CryptographicException ex)
        {
            await plaintext.DisposeAsync();
            throw new InvalidOperationException(
                $"The workspace file does not open with this ML-KEM key (its public key has SHA-256 {MlKemKeys.PublicKeySha256(privateKey)}): " +
                "it was sealed to another key, or it was changed.", ex);
        }
        catch
        {
            await plaintext.DisposeAsync();
            throw;
        }
    }
}
