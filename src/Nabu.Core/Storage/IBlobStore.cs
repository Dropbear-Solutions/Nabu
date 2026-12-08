namespace Nabu.Core.Storage;

/// <summary>
/// DEP-06: binary storage for screenshots, thumbnails and exports.
/// The MVP ships a local-disk implementation (a Docker volume); Azure Blob (v1) implements the same interface.
/// Keys are opaque, validated by <see cref="BlobKeys"/>, and must never appear in a public, unsigned URL (SEC-15).
/// </summary>
public interface IBlobStore
{
    /// <summary>Stores <paramref name="content"/> under <paramref name="key"/>, replacing any existing blob.</summary>
    Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default);

    /// <summary>Opens a blob for reading, or returns <see langword="null"/> when it does not exist.</summary>
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Deletes a blob. Deleting a missing blob is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the blobs in a folder and its subfolders, in no particular order. <paramref name="folder"/> is a key
    /// prefix ending in <c>/</c>, such as <c>guides/</c>. Used by housekeeping to find blobs nothing refers to.
    /// </summary>
    IAsyncEnumerable<BlobItem> ListAsync(string folder, CancellationToken cancellationToken = default);
}

/// <summary>A stored blob: its key and when it was last written.</summary>
public sealed record BlobItem(string Key, DateTime LastModifiedUtc);
