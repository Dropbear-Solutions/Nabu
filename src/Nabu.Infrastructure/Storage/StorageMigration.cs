using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Storage;

namespace Nabu.Infrastructure.Storage;

/// <summary>
/// DEP-06: what <see cref="StorageMigration.CopyAsync"/> did. <see cref="Replaced"/> counts files the target had with
/// different contents, copied again from the source.
/// </summary>
public sealed record StorageMigrationResult(int Copied, int AlreadyThere, int Failed, int Replaced = 0);

/// <summary>
/// DEP-06 (ADR 0050): copies every blob from the configured store to the other one (local disk to Azure Blob, or
/// back), byte for byte: blobs encrypted at rest (SEC-10) stay sealed, as the same key opens them wherever they are.
/// Each copy is read back and compared before it counts. A blob the target already has is compared with the source
/// too (SHA-256 of both): the same, it is left alone, so the command can run again after an interruption, or once more
/// after the server is stopped to pick up the last new blobs; different (a half-finished or foreign copy), it is copied
/// again from the source, which is the one the server has been using.
/// Nothing is deleted from the source: the operator does that once the server runs on the new store.
/// </summary>
public sealed partial class StorageMigration(
    IOptions<StorageOptions> options,
    LocalDiskBlobStore disk,
    AzureBlobStore azure,
    ILogger<StorageMigration> logger)
{
    /// <summary>
    /// Copies everything from <paramref name="source"/> to <paramref name="target"/> (<c>LocalDisk</c> or
    /// <c>AzureBlob</c>), which must not be the configured store. The source may be null; when named (the brief's
    /// <c>--from</c>) it must be the configured store: the files come from the store the server uses, read with its
    /// settings, so naming another one is refused with what to do instead.
    /// </summary>
    public async Task<StorageMigrationResult> CopyAsync(string? source, string target, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var storage = options.Value;
        var configured = storage.IsAzureBlob ? StorageOptions.AzureBlobProvider : StorageOptions.LocalDiskProvider;
        if (source is not null)
        {
            if (!string.Equals(source, StorageOptions.LocalDiskProvider, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(source, StorageOptions.AzureBlobProvider, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Copy from {StorageOptions.LocalDiskProvider} or {StorageOptions.AzureBlobProvider}.", nameof(source));
            }

            if (!string.Equals(source, configured, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The server stores its files in {configured} (Storage:Provider), not in {source}: storage migrate copies from the store " +
                    $"the server uses. Run it with --from {configured}, or set Storage__Provider={source} first if the files are there.");
            }
        }

        var toAzure = string.Equals(target, StorageOptions.AzureBlobProvider, StringComparison.OrdinalIgnoreCase);
        var toDisk = string.Equals(target, StorageOptions.LocalDiskProvider, StringComparison.OrdinalIgnoreCase);
        if (!toAzure && !toDisk)
        {
            throw new ArgumentException($"Copy to {StorageOptions.LocalDiskProvider} or {StorageOptions.AzureBlobProvider}.", nameof(target));
        }

        if ((toAzure && storage.IsAzureBlob) || (toDisk && storage.IsLocalDisk))
        {
            throw new InvalidOperationException($"The server already stores its files in {target}: copy to the other store.");
        }

        if (toAzure && !storage.AzureBlob.IsConfigured)
        {
            throw new InvalidOperationException("Set Storage:AzureBlob:AccountUrl or Storage:AzureBlob:ConnectionString first.");
        }

        IBlobStore from = toAzure ? disk : azure;
        IBlobStore destination = toAzure ? azure : disk;
        var items = toAzure ? disk.ListEverythingAsync() : azure.ListEverythingAsync(cancellationToken);
        int copied = 0, there = 0, failed = 0, replaced = 0;
        await foreach (var item in items.WithCancellation(cancellationToken))
        {
            try
            {
                var existing = await destination.ExistsAsync(item.Key, cancellationToken)
                    ? await SameAsync(from, destination, item.Key, cancellationToken)
                    : (bool?)null;
                if (existing == true)
                {
                    there++;
                }
                else if (await CopyOneAsync(from, destination, item.Key, cancellationToken))
                {
                    if (existing == false)
                    {
                        LogReplaced(item.Key);
                        replaced++;
                    }
                    else
                    {
                        copied++;
                    }
                }
                else
                {
                    failed++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(ex, item.Key);
                failed++;
            }

            progress?.Report(copied + there + failed);
        }

        return new StorageMigrationResult(copied, there, failed, replaced);
    }

    /// <summary>Whether the target's copy of <paramref name="key"/> has the same bytes as the source's.</summary>
    private static async Task<bool> SameAsync(IBlobStore source, IBlobStore destination, string key, CancellationToken cancellationToken)
    {
        byte[]? expected;
        await using (var read = await source.OpenReadAsync(key, cancellationToken))
        {
            expected = read is null ? null : await SHA256.HashDataAsync(read, cancellationToken);
        }

        if (expected is null)
        {
            return true; // Deleted from the source since it was listed: nothing to compare or copy.
        }

        await using var copy = await destination.OpenReadAsync(key, cancellationToken);
        if (copy is null)
        {
            return false;
        }

        var actual = await SHA256.HashDataAsync(copy, cancellationToken);
        return expected.AsSpan().SequenceEqual(actual);
    }

    private async Task<bool> CopyOneAsync(IBlobStore source, IBlobStore destination, string key, CancellationToken cancellationToken)
    {
        byte[] data;
        await using (var read = await source.OpenReadAsync(key, cancellationToken))
        {
            if (read is null)
            {
                return true; // Deleted since it was listed (the clean-up, say): nothing to copy.
            }

            using var buffer = new MemoryStream();
            await read.CopyToAsync(buffer, cancellationToken);
            data = buffer.ToArray();
        }

        using (var write = new MemoryStream(data, writable: false))
        {
            await destination.PutAsync(key, write, cancellationToken);
        }

        // Read back and compare: the source is the only other copy.
        await using var check = await destination.OpenReadAsync(key, cancellationToken);
        var expected = SHA256.HashData(data);
        var actual = check is null ? null : await SHA256.HashDataAsync(check, cancellationToken);
        if (actual is null || !expected.AsSpan().SequenceEqual(actual))
        {
            LogMismatch(key);
            return false;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Copying blob {Key} failed; run the command again to retry it.")]
    private partial void LogFailed(Exception exception, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Blob {Key} was already in the target store with different contents; it was copied again from the source.")]
    private partial void LogReplaced(string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The copy of blob {Key} reads back differently; run the command again to retry it.")]
    private partial void LogMismatch(string key);
}
