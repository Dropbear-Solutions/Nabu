using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Nabu.Core.Storage;

namespace Nabu.Infrastructure.Storage;

/// <summary>
/// SEC-10: optional encryption at rest for any <see cref="IBlobStore"/>. Each blob is sealed with AES-256-GCM using a
/// fresh random nonce, and the blob key is bound in as associated data so ciphertext cannot be swapped between keys.
/// <para>
/// Layout: <c>"NBE1"</c> (4 bytes) | nonce (12) | tag (16) | ciphertext. Blobs written before encryption was switched on
/// have no header and are read as plain text, so the setting can be turned on for an existing install.
/// </para>
/// </summary>
public sealed class EncryptedBlobStore : IBlobStore, IDisposable
{
    private static ReadOnlySpan<byte> Magic => "NBE1"u8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 4 + NonceSize + TagSize;

    /// <summary>Blobs are sealed in memory; anything larger than this is refused rather than risking memory exhaustion.</summary>
    public const long MaxBlobSize = 512L * 1024 * 1024;

    private readonly IBlobStore _inner;
    private readonly AesGcm _aes;
    private readonly ILogger<EncryptedBlobStore> _logger;

    public EncryptedBlobStore(IBlobStore inner, byte[] key, ILogger<EncryptedBlobStore> logger)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
        {
            throw new ArgumentException("The encryption key must be 32 bytes.", nameof(key));
        }

        _inner = inner;
        _aes = new AesGcm(key, TagSize);
        _logger = logger;
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        BlobKeys.EnsureValid(key);

        byte[] plaintext;
        using (var buffer = new MemoryStream())
        {
            await content.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length > MaxBlobSize)
            {
                throw new InvalidOperationException("The blob is too large to encrypt.");
            }

            plaintext = buffer.ToArray();
        }

        var sealedBlob = new byte[HeaderSize + plaintext.Length];
        Magic.CopyTo(sealedBlob);
        var nonce = sealedBlob.AsSpan(4, NonceSize);
        var tag = sealedBlob.AsSpan(4 + NonceSize, TagSize);
        RandomNumberGenerator.Fill(nonce);
        _aes.Encrypt(nonce, plaintext, sealedBlob.AsSpan(HeaderSize), tag, AssociatedData(key));
        CryptographicOperations.ZeroMemory(plaintext);

        using var sealedStream = new MemoryStream(sealedBlob, writable: false);
        await _inner.PutAsync(key, sealedStream, cancellationToken);
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var stored = await _inner.OpenReadAsync(key, cancellationToken);
        if (stored is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await stored.CopyToAsync(buffer, cancellationToken);
        var data = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);

        if (data.Length < HeaderSize || !data[..4].SequenceEqual(Magic))
        {
            _logger.LogDebug("Blob {BlobKey} has no encryption header; reading it as written before encryption was enabled.", key);
            return new MemoryStream(data.ToArray(), writable: false);
        }

        var plaintext = new byte[data.Length - HeaderSize];
        try
        {
            _aes.Decrypt(data.Slice(4, NonceSize), data[HeaderSize..], data.Slice(4 + NonceSize, TagSize), plaintext, AssociatedData(key));
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException($"Blob '{key}' failed integrity verification (wrong key or tampered data).", ex);
        }

        return new MemoryStream(plaintext, writable: false);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
        _inner.ExistsAsync(key, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        _inner.DeleteAsync(key, cancellationToken);

    public IAsyncEnumerable<BlobItem> ListAsync(string folder, CancellationToken cancellationToken = default) =>
        _inner.ListAsync(folder, cancellationToken);

    public void Dispose() => _aes.Dispose();

    private static byte[] AssociatedData(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        var aad = new byte[bytes.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(aad, 1); // format version
        bytes.CopyTo(aad, 4);
        return aad;
    }
}
