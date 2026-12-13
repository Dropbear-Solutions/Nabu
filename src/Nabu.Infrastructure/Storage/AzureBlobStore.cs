using System.Runtime.CompilerServices;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;
using Nabu.Core.Storage;
using BlobItem = Nabu.Core.Storage.BlobItem;

namespace Nabu.Infrastructure.Storage;

/// <summary>
/// DEP-06 (ADR 0050): section <c>Storage:AzureBlob</c>, used when <c>Storage:Provider</c> is <c>AzureBlob</c>. Either a
/// connection string (a secret: from an environment variable or a Docker secret, never committed) or the container's
/// service address with the server's Azure identity (managed identity, workload identity, or the environment's
/// credentials), which needs no secret at all.
/// </summary>
public sealed class AzureBlobOptions
{
    /// <summary>A storage account connection string, with its key or a shared access signature. Secret.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>The blob service's address, such as <c>https://account.blob.core.windows.net</c>, used with the server's Azure identity.</summary>
    public string AccountUrl { get; set; } = string.Empty;

    /// <summary>
    /// The old name of <see cref="AccountUrl"/>. While it is set it is used instead, and the server warns at start-up
    /// (<see cref="Configuration.OldSettingNames"/>).
    /// </summary>
    public string ServiceUri { get; set; } = string.Empty;

    /// <summary>
    /// Whether, with no <see cref="ConnectionString"/>, Nabu signs in to the storage account with the server's Azure
    /// identity (managed identity, workload identity, or the environment's credentials). Default true. False needs a
    /// connection string.
    /// </summary>
    public bool UseManagedIdentity { get; set; } = true;

    /// <summary>The container that holds every blob; made at start-up if it does not exist.</summary>
    public string ContainerName { get; set; } = "nabu";

    /// <summary>The account address in use: the old <see cref="ServiceUri"/> while it is set, otherwise <see cref="AccountUrl"/>.</summary>
    internal string Address => string.IsNullOrWhiteSpace(ServiceUri) ? AccountUrl : ServiceUri;

    internal bool IsConfigured => !string.IsNullOrWhiteSpace(ConnectionString)
        || (UseManagedIdentity && Uri.TryCreate(Address, UriKind.Absolute, out _));
}

/// <summary>
/// DEP-06 (ADR 0050): blobs in an Azure Storage container, one blob per key, named as the key. It behaves as
/// <see cref="LocalDiskBlobStore"/> does: a write replaces the blob whole (readers never see half of it, as Azure
/// commits a blob in one operation), a missing blob reads as null, and deleting a missing blob is not an error. SEC-10
/// encryption at rest wraps it as it wraps the local disk, so the storage account only ever holds sealed bytes.
/// </summary>
public sealed class AzureBlobStore : IBlobStore
{
    private readonly Lazy<BlobContainerClient> _client;
    private readonly Lazy<Task> _created;

    public AzureBlobStore(IOptions<StorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var azure = options.Value.AzureBlob;

        // Made on first use: a server on the local disk resolves this store only to copy files to Azure.
        _client = new Lazy<BlobContainerClient>(() => string.IsNullOrWhiteSpace(azure.ConnectionString)
            ? new BlobServiceClient(new Uri(azure.Address), new DefaultAzureCredential()).GetBlobContainerClient(azure.ContainerName)
            : new BlobContainerClient(azure.ConnectionString, azure.ContainerName));
        _created = new Lazy<Task>(() => _client.Value.CreateIfNotExistsAsync());
    }

    private BlobContainerClient Container => _client.Value;

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await _created.Value;
        await Blob(key).UploadAsync(content, new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "application/octet-stream" } }, cancellationToken);
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        await _created.Value;
        try
        {
            var download = await Blob(key).DownloadStreamingAsync(cancellationToken: cancellationToken);
            return download.Value.Content;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        await _created.Value;
        return (await Blob(key).ExistsAsync(cancellationToken)).Value;
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        await _created.Value;
        await Blob(key).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken);
    }

    public async IAsyncEnumerable<BlobItem> ListAsync(string folder, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!BlobKeys.IsValidFolder(folder))
        {
            throw new ArgumentException("The folder is not valid.", nameof(folder));
        }

        await _created.Value;
        await foreach (var blob in Container.GetBlobsAsync(new GetBlobsOptions { Prefix = folder }, cancellationToken))
        {
            yield return new BlobItem(blob.Name, blob.Properties.LastModified?.UtcDateTime ?? DateTime.UtcNow);
        }
    }

    /// <summary>DEP-06 (ADR 0050): every blob in the container, for <c>storage migrate</c> and backups.</summary>
    internal async IAsyncEnumerable<BlobItem> ListEverythingAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await _created.Value;
        await foreach (var blob in Container.GetBlobsAsync(cancellationToken: cancellationToken))
        {
            if (BlobKeys.IsValid(blob.Name))
            {
                yield return new BlobItem(blob.Name, blob.Properties.LastModified?.UtcDateTime ?? DateTime.UtcNow);
            }
        }
    }

    private BlobClient Blob(string key)
    {
        if (!BlobKeys.IsValid(key))
        {
            throw new ArgumentException("The blob key is not valid.", nameof(key));
        }

        return Container.GetBlobClient(key);
    }
}
