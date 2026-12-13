using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Storage;

/// <summary>
/// SEC-10: optional encryption at rest for any <see cref="IBlobStore"/>. Each blob is sealed with AES-256-GCM using a
/// fresh random nonce, and the blob key is bound in as associated data so ciphertext cannot be swapped between keys.
/// <para>
/// Layout: <c>"NBE1"</c> (4 bytes) | nonce (12) | tag (16) | ciphertext. Blobs written before encryption was switched on
/// have no header and are read as plain text, so the setting can be turned on for an existing install.
/// </para>
/// <para>
/// NFR-09 (ADR 0087): with an ML-KEM-768 key as well, new blobs are <c>"NBE2"</c> (4 bytes) | a one-shot
/// <see cref="PostQuantumEnvelope"/> (1,124 bytes and the ciphertext). Its content key comes from both the ML-KEM shared
/// secret and the storage key, so it stays secret while either holds, and the blob key is bound in as with NBE1. NBE1
/// and plain blobs stay readable, so the ML-KEM key can be added to an existing install.
/// </para>
/// </summary>
public sealed class EncryptedBlobStore : IBlobStore, IDisposable
{
    private static ReadOnlySpan<byte> Magic => "NBE1"u8;
    private static ReadOnlySpan<byte> HybridMagic => "NBE2"u8;
    private const string HybridPurpose = "Nabu.Storage.Blob.NBE2";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 4 + NonceSize + TagSize;

    /// <summary>Blobs are sealed in memory; anything larger than this is refused rather than risking memory exhaustion.</summary>
    public const long MaxBlobSize = 512L * 1024 * 1024;

    private readonly IBlobStore _inner;
    private readonly AesGcm _aes;
    private readonly ILogger<EncryptedBlobStore> _logger;
    private readonly MLKem? _mlKem;
    private readonly byte[] _key;

    public EncryptedBlobStore(IBlobStore inner, byte[] key, ILogger<EncryptedBlobStore> logger)
        : this(inner, key, mlKem: null, logger)
    {
    }

    /// <summary>
    /// With <paramref name="mlKem"/> (an ML-KEM-768 private key, which the caller keeps and disposes), new blobs are
    /// NBE2; without it, NBE1.
    /// </summary>
    public EncryptedBlobStore(IBlobStore inner, byte[] key, MLKem? mlKem, ILogger<EncryptedBlobStore> logger)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
        {
            throw new ArgumentException("The encryption key must be 32 bytes.", nameof(key));
        }

        _inner = inner;
        _aes = new AesGcm(key, TagSize);
        _key = key.ToArray();
        _mlKem = mlKem;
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

        byte[] sealedBlob;
        if (_mlKem is not null)
        {
            sealedBlob = new byte[4 + PostQuantumEnvelope.SealedLength(plaintext.Length)];
            HybridMagic.CopyTo(sealedBlob);
            PostQuantumEnvelope.Seal(_mlKem, plaintext, sealedBlob.AsSpan(4), HybridContext(key));
        }
        else
        {
            sealedBlob = new byte[HeaderSize + plaintext.Length];
            Magic.CopyTo(sealedBlob);
            var nonce = sealedBlob.AsSpan(4, NonceSize);
            var tag = sealedBlob.AsSpan(4 + NonceSize, TagSize);
            RandomNumberGenerator.Fill(nonce);
            _aes.Encrypt(nonce, plaintext, sealedBlob.AsSpan(HeaderSize), tag, AssociatedData(key));
        }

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

        if (data.Length >= 4 && data[..4].SequenceEqual(HybridMagic))
        {
            return new MemoryStream(OpenHybrid(key, data[4..]), writable: false);
        }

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

    public void Dispose()
    {
        _aes.Dispose();
        CryptographicOperations.ZeroMemory(_key);
    }

    private byte[] OpenHybrid(string key, ReadOnlySpan<byte> envelope)
    {
        if (_mlKem is null)
        {
            throw new CryptographicException(
                $"Blob '{key}' is sealed with an ML-KEM key as well as the storage key (NBE2), but no ML-KEM key is set. " +
                "Set Storage:Encryption:MlKemPrivateKeyPath to the key it was sealed with.");
        }

        try
        {
            return PostQuantumEnvelope.Open(_mlKem, envelope, HybridContext(key));
        }
        catch (CryptographicException ex)
        {
            throw new CryptographicException($"Blob '{key}' failed integrity verification (wrong key or tampered data).", ex);
        }
    }

    /// <summary>NBE2: both keys, and the blob key with the format version, as NBE1 binds it.</summary>
    private PostQuantumEnvelopeContext HybridContext(string key) =>
        new(HybridPurpose) { AssociatedData = AssociatedData(key, version: 2), AdditionalKey = _key };

    private static byte[] AssociatedData(string key, int version = 1)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        var aad = new byte[bytes.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(aad, version); // format version
        bytes.CopyTo(aad, 4);
        return aad;
    }
}
