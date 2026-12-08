using Microsoft.Extensions.Options;
using Nabu.Core.Storage;

namespace Nabu.Infrastructure.Storage;

/// <summary>DEP-06: stores blobs as files under <see cref="StorageOptions.RootPath"/> (a Docker volume).</summary>
public sealed class LocalDiskBlobStore : IBlobStore
{
    private readonly string _root;

    public LocalDiskBlobStore(IOptions<StorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _root = Path.GetFullPath(options.Value.RootPath);
        Directory.CreateDirectory(_root);
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = ResolvePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Write to a temporary file first, then move it into place, so readers never see a half-written blob.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await content.CopyToAsync(file, cancellationToken);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(key);
        if (!File.Exists(path))
        {
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(File.Exists(ResolvePath(key)));

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(key);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public IAsyncEnumerable<BlobItem> ListAsync(string folder, CancellationToken cancellationToken = default)
    {
        if (!BlobKeys.IsValidFolder(folder))
        {
            throw new ArgumentException("The folder is not valid.", nameof(folder));
        }

        var directory = Path.GetDirectoryName(ResolvePath(folder + "x"))!;
        if (!Directory.Exists(directory))
        {
            return AsyncEnumerable.Empty<BlobItem>();
        }

        // Files that are not valid keys (none should exist) are left alone: only keys can be deleted afterwards.
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .Select(file => new BlobItem(Path.GetRelativePath(_root, file.FullName).Replace(Path.DirectorySeparatorChar, '/'), file.LastWriteTimeUtc))
            .Where(item => BlobKeys.IsValid(item.Key))
            .ToAsyncEnumerable();
    }

    /// <summary>DEP-06 (ADR 0050): every blob in the store, for <c>storage migrate</c> and backups.</summary>
    internal IAsyncEnumerable<BlobItem> ListEverythingAsync() =>
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(".tmp", StringComparison.Ordinal))
            .Select(path => new FileInfo(path))
            .Select(file => new BlobItem(Path.GetRelativePath(_root, file.FullName).Replace(Path.DirectorySeparatorChar, '/'), file.LastWriteTimeUtc))
            .Where(item => BlobKeys.IsValid(item.Key))
            .ToAsyncEnumerable();

    private string ResolvePath(string key)
    {
        BlobKeys.EnsureValid(key);
        var path = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));

        // Defence in depth: the key pattern already forbids "..", but never resolve outside the root.
        if (!path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("The blob key resolves outside the storage root.", nameof(key));
        }

        return path;
    }
}
