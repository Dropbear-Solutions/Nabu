using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Nabu.Infrastructure.Security;

/// <summary>
/// SEC-10, NFR-09 (ADR 0087): a hybrid post-quantum envelope. ML-KEM-768 (FIPS 203) encapsulates a fresh shared secret
/// to the recipient's public key; HKDF-SHA256 turns it, together with an optional second secret that the caller holds
/// (<see cref="PostQuantumEnvelopeContext.AdditionalKey"/>, such as <c>Storage:Encryption:Key</c>), into a one-time
/// AES-256-GCM key; AES-256-GCM seals the data. With an additional key the content key stays secret as long as either
/// ML-KEM or that key holds, and only someone with that key can make an envelope the reader accepts (the ML-KEM public
/// key alone is not enough).
/// <para>
/// Header (<see cref="HeaderSize"/> bytes): <c>"NPQE"</c> (4) | version 1 (1) | KEM 2 = ML-KEM-768 (1) | flags (1: bit 0
/// an additional key is mixed in, bit 1 chunked) | reserved 0 (1) | ML-KEM ciphertext (1088). A chunked envelope adds
/// the chunk size (4, big-endian). The content key is HKDF-SHA256 with the ML-KEM shared secret followed by the
/// additional key as input, the whole header as salt, and the purpose and associated data (length-prefixed) as info,
/// so changing any header byte, the purpose or the associated data makes the envelope fail to open.
/// </para>
/// <para>
/// One-shot (<see cref="Seal(MLKem, ReadOnlySpan{byte}, PostQuantumEnvelopeContext)"/>): header | nonce (12, random) |
/// tag (16) | ciphertext, about 1.1 KB more than the data. For data that fits in memory, such as stored files.
/// </para>
/// <para>
/// Chunked (<see cref="SealAsync(MLKem, Stream, Stream, PostQuantumEnvelopeContext, CancellationToken)"/>): header |
/// chunks, each ciphertext (the chunk size, the last one shorter and possibly empty) | tag (16). Chunk <c>i</c> uses the
/// nonce <c>i</c> (11 bytes, big-endian) | 1 for the last chunk, else 0 (the key is used for one envelope only), so
/// chunks cannot be reordered, dropped or cut off unnoticed. For data of any size (backups, exports): it never holds
/// more than one chunk in memory. A reader writes each chunk once it is verified, so it must not use the output until
/// <see cref="OpenAsync"/> has returned (write to a temporary file, then move it into place).
/// </para>
/// </summary>
public static class PostQuantumEnvelope
{
    public const byte Version = 1;

    /// <summary>The KEM in the header: 2 is ML-KEM-768 (1 and 3 are kept for ML-KEM-512 and ML-KEM-1024).</summary>
    public const byte MlKem768 = 2;

    /// <summary>The size of an ML-KEM-768 ciphertext.</summary>
    public const int KemCiphertextSize = 1088;

    public const int HeaderSize = 8 + KemCiphertextSize;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    /// <summary>What a one-shot envelope adds to the data: 1,124 bytes.</summary>
    public const int Overhead = HeaderSize + NonceSize + TagSize;

    public const int ChunkedHeaderSize = HeaderSize + 4;
    public const int DefaultChunkSize = 64 * 1024;

    /// <summary>The largest chunk a reader accepts, so a forged header cannot make it allocate gigabytes.</summary>
    public const int MaxChunkSize = 16 * 1024 * 1024;

    private const byte AdditionalKeyFlag = 1;
    private const byte ChunkedFlag = 2;
    private const int SharedSecretSize = 32;
    private const int KeySize = 32;
    private static ReadOnlySpan<byte> Magic => "NPQE"u8;
    private static ReadOnlySpan<byte> InfoLabel => "Nabu post-quantum envelope v1\0"u8;

    /// <summary>The ML-KEM parameter set the envelope uses.</summary>
    public static MLKemAlgorithm Algorithm => MLKemAlgorithm.MLKem768;

    /// <summary>
    /// Whether this system can use ML-KEM: OpenSSL 3.5 or later on Linux, or Windows with ML-KEM in CNG. Nothing in
    /// this class works without it.
    /// </summary>
    public static bool IsSupported => MLKem.IsSupported;

    /// <summary>The bytes every envelope starts with, so a sealed file can be told from another before opening it.</summary>
    public const int MagicSize = 4;

    /// <summary>Whether <paramref name="start"/> (at least <see cref="MagicSize"/> bytes) begins like an envelope.</summary>
    public static bool StartsLikeEnvelope(ReadOnlySpan<byte> start) => start.StartsWith(Magic);

    /// <summary>The size of a one-shot envelope holding <paramref name="plaintextLength"/> bytes.</summary>
    public static int SealedLength(int plaintextLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plaintextLength);
        return checked(Overhead + plaintextLength);
    }

    /// <summary>Seals <paramref name="plaintext"/> to <paramref name="recipient"/> (its public key is enough).</summary>
    public static byte[] Seal(MLKem recipient, ReadOnlySpan<byte> plaintext, PostQuantumEnvelopeContext context)
    {
        var envelope = new byte[SealedLength(plaintext.Length)];
        Seal(recipient, plaintext, envelope, context);
        return envelope;
    }

    /// <summary>Seals into <paramref name="destination"/>, which must be <see cref="SealedLength"/> bytes long.</summary>
    public static void Seal(MLKem recipient, ReadOnlySpan<byte> plaintext, Span<byte> destination, PostQuantumEnvelopeContext context)
    {
        CheckRecipient(recipient);
        ArgumentNullException.ThrowIfNull(context);
        if (destination.Length != SealedLength(plaintext.Length))
        {
            throw new ArgumentException("The destination must be exactly as long as the sealed envelope.", nameof(destination));
        }

        var header = destination[..HeaderSize];
        var key = Begin(recipient, header, context, chunked: false);
        try
        {
            var nonce = destination.Slice(HeaderSize, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, destination[Overhead..], destination.Slice(HeaderSize + NonceSize, TagSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Opens a one-shot envelope with the private key it was sealed to and the same context. Throws a
    /// <see cref="CryptographicException"/> if the key or the context is wrong or any byte was changed.
    /// </summary>
    public static byte[] Open(MLKem recipient, ReadOnlySpan<byte> envelope, PostQuantumEnvelopeContext context)
    {
        CheckRecipient(recipient);
        ArgumentNullException.ThrowIfNull(context);
        if (envelope.Length < Overhead)
        {
            throw new CryptographicException("The post-quantum envelope is too short.");
        }

        var header = envelope[..HeaderSize];
        if ((ReadFlags(header, context) & ChunkedFlag) != 0)
        {
            throw new CryptographicException("The post-quantum envelope is chunked: open it as a stream.");
        }

        var key = Derive(recipient, header, context);
        var plaintext = new byte[envelope.Length - Overhead];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(envelope.Slice(HeaderSize, NonceSize), envelope[Overhead..], envelope.Slice(HeaderSize + NonceSize, TagSize), plaintext);
            return plaintext;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw IntegrityFailure(ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Seals everything read from <paramref name="plaintext"/> into <paramref name="destination"/>, a chunk at a time.</summary>
    public static Task SealAsync(MLKem recipient, Stream plaintext, Stream destination, PostQuantumEnvelopeContext context, CancellationToken cancellationToken = default) =>
        SealAsync(recipient, plaintext, destination, context, DefaultChunkSize, cancellationToken);

    /// <summary>As above, with chunks of <paramref name="chunkSize"/> bytes (from 1 to <see cref="MaxChunkSize"/>).</summary>
    public static async Task SealAsync(
        MLKem recipient, Stream plaintext, Stream destination, PostQuantumEnvelopeContext context, int chunkSize, CancellationToken cancellationToken = default)
    {
        CheckRecipient(recipient);
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(chunkSize, MaxChunkSize);

        var header = new byte[ChunkedHeaderSize];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(HeaderSize), chunkSize);
        var key = Begin(recipient, header, context, chunked: true);
        var input = ArrayPool<byte>.Shared.Rent(chunkSize);
        var output = ArrayPool<byte>.Shared.Rent(chunkSize + TagSize);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            await destination.WriteAsync(header, cancellationToken);
            var nonce = new byte[NonceSize];
            for (ulong index = 0; ; index++)
            {
                var read = await plaintext.ReadAtLeastAsync(input.AsMemory(0, chunkSize), chunkSize, throwOnEndOfStream: false, cancellationToken);
                var last = read < chunkSize;
                ChunkNonce(index, last, nonce);
                aes.Encrypt(nonce, input.AsSpan(0, read), output.AsSpan(0, read), output.AsSpan(read, TagSize));
                await destination.WriteAsync(output.AsMemory(0, read + TagSize), cancellationToken);
                if (last)
                {
                    return;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(input.AsSpan(0, chunkSize));
            ArrayPool<byte>.Shared.Return(input);
            ArrayPool<byte>.Shared.Return(output);
        }
    }

    /// <summary>
    /// Opens a chunked envelope, writing each chunk to <paramref name="destination"/> once it is verified. Throws a
    /// <see cref="CryptographicException"/> on a wrong key or context, a changed byte, or an envelope cut short, possibly
    /// after writing earlier chunks: use the output only once this returns.
    /// </summary>
    public static async Task OpenAsync(MLKem recipient, Stream envelope, Stream destination, PostQuantumEnvelopeContext context, CancellationToken cancellationToken = default)
    {
        CheckRecipient(recipient);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(context);

        var header = new byte[ChunkedHeaderSize];
        if (await envelope.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken) < header.Length)
        {
            throw new CryptographicException("The post-quantum envelope is too short.");
        }

        if ((ReadFlags(header.AsSpan(0, HeaderSize), context) & ChunkedFlag) == 0)
        {
            throw new CryptographicException("The post-quantum envelope is not chunked: open it in one piece.");
        }

        var chunkSize = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(HeaderSize));
        if (chunkSize is < 1 or > MaxChunkSize)
        {
            throw new CryptographicException("The post-quantum envelope has an invalid chunk size.");
        }

        var key = Derive(recipient, header, context);
        var input = ArrayPool<byte>.Shared.Rent(chunkSize + TagSize);
        var output = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            var nonce = new byte[NonceSize];
            for (ulong index = 0; ; index++)
            {
                // A full chunk is never the last: a multiple of the chunk size ends with an empty last chunk.
                var read = await envelope.ReadAtLeastAsync(input.AsMemory(0, chunkSize + TagSize), chunkSize + TagSize, throwOnEndOfStream: false, cancellationToken);
                if (read < TagSize)
                {
                    throw new CryptographicException("The post-quantum envelope was cut short.");
                }

                var last = read < chunkSize + TagSize;
                var length = read - TagSize;
                ChunkNonce(index, last, nonce);
                try
                {
                    aes.Decrypt(nonce, input.AsSpan(0, length), input.AsSpan(length, TagSize), output.AsSpan(0, length));
                }
                catch (AuthenticationTagMismatchException ex)
                {
                    throw IntegrityFailure(ex);
                }

                await destination.WriteAsync(output.AsMemory(0, length), cancellationToken);
                if (last)
                {
                    return;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(output.AsSpan(0, chunkSize));
            ArrayPool<byte>.Shared.Return(input);
            ArrayPool<byte>.Shared.Return(output);
        }
    }

    private static void CheckRecipient(MLKem recipient)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        if (recipient.Algorithm != Algorithm)
        {
            throw new ArgumentException($"The key is {recipient.Algorithm.Name}; the envelope uses {Algorithm.Name}.", nameof(recipient));
        }
    }

    /// <summary>Writes the header (the chunk size, if any, is already there), encapsulates, and derives the content key.</summary>
    private static byte[] Begin(MLKem recipient, Span<byte> header, PostQuantumEnvelopeContext context, bool chunked)
    {
        Magic.CopyTo(header);
        header[4] = Version;
        header[5] = MlKem768;
        header[6] = (byte)((context.AdditionalKey.IsEmpty ? 0 : AdditionalKeyFlag) | (chunked ? ChunkedFlag : 0));
        header[7] = 0;
        Span<byte> sharedSecret = stackalloc byte[SharedSecretSize];
        try
        {
            recipient.Encapsulate(header.Slice(8, KemCiphertextSize), sharedSecret);
            return DeriveKey(sharedSecret, header, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
        }
    }

    /// <summary>Decapsulates the shared secret in <paramref name="header"/> and derives the content key.</summary>
    private static byte[] Derive(MLKem recipient, ReadOnlySpan<byte> header, PostQuantumEnvelopeContext context)
    {
        Span<byte> sharedSecret = stackalloc byte[SharedSecretSize];
        try
        {
            // ML-KEM never fails on a wrong key: it gives a different secret, and the tag check fails instead.
            recipient.Decapsulate(header.Slice(8, KemCiphertextSize), sharedSecret);
            return DeriveKey(sharedSecret, header, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
        }
    }

    private static byte ReadFlags(ReadOnlySpan<byte> header, PostQuantumEnvelopeContext context)
    {
        if (!header[..4].SequenceEqual(Magic))
        {
            throw new CryptographicException("The data is not a post-quantum envelope.");
        }

        if (header[4] != Version)
        {
            throw new CryptographicException($"The post-quantum envelope is version {header[4]}, which this version of Nabu cannot read.");
        }

        if (header[5] != MlKem768 || (header[6] & ~(AdditionalKeyFlag | ChunkedFlag)) != 0 || header[7] != 0)
        {
            throw new CryptographicException("The post-quantum envelope uses a KEM or an option this version of Nabu does not know.");
        }

        // Strict both ways: accepting an envelope without the additional key would let anyone with the public key forge one.
        var hasAdditionalKey = (header[6] & AdditionalKeyFlag) != 0;
        if (hasAdditionalKey != !context.AdditionalKey.IsEmpty)
        {
            throw new CryptographicException(hasAdditionalKey
                ? "The post-quantum envelope was sealed with an additional key as well, and none was given."
                : "The post-quantum envelope was sealed without the additional key that was given.");
        }

        return header[6];
    }

    private static byte[] DeriveKey(ReadOnlySpan<byte> sharedSecret, ReadOnlySpan<byte> header, PostQuantumEnvelopeContext context)
    {
        var additionalKey = context.AdditionalKey.Span;
        var inputKey = new byte[sharedSecret.Length + additionalKey.Length];
        var key = new byte[KeySize];
        try
        {
            sharedSecret.CopyTo(inputKey);
            additionalKey.CopyTo(inputKey.AsSpan(sharedSecret.Length));
            HKDF.DeriveKey(HashAlgorithmName.SHA256, inputKey, key, salt: header, info: Info(context));
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(inputKey);
        }
    }

    /// <summary>The label, then the purpose and the associated data, each after its length, so no two contexts collide.</summary>
    private static byte[] Info(PostQuantumEnvelopeContext context)
    {
        var purpose = Encoding.UTF8.GetBytes(context.Purpose);
        var associatedData = context.AssociatedData.Span;
        var info = new byte[InfoLabel.Length + 4 + purpose.Length + 4 + associatedData.Length];
        var at = info.AsSpan();
        InfoLabel.CopyTo(at);
        at = at[InfoLabel.Length..];
        BinaryPrimitives.WriteInt32BigEndian(at, purpose.Length);
        purpose.CopyTo(at[4..]);
        at = at[(4 + purpose.Length)..];
        BinaryPrimitives.WriteInt32BigEndian(at, associatedData.Length);
        associatedData.CopyTo(at[4..]);
        return info;
    }

    private static void ChunkNonce(ulong index, bool last, Span<byte> nonce)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(3, 8), index);
        nonce[11] = last ? (byte)1 : (byte)0;
    }

    private static CryptographicException IntegrityFailure(Exception inner) =>
        new("The post-quantum envelope failed integrity verification: wrong key, wrong context, or changed data.", inner);
}

/// <summary>
/// What a <see cref="PostQuantumEnvelope"/> is bound to. Opening needs the same purpose, associated data and additional
/// key as sealing; none of them is stored in the envelope.
/// </summary>
public sealed class PostQuantumEnvelopeContext
{
    public PostQuantumEnvelopeContext(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        Purpose = purpose;
    }

    /// <summary>What the envelope is for (such as <c>Nabu.Storage.Blob.NBE2</c>), so one made for one use opens for no other.</summary>
    public string Purpose { get; }

    /// <summary>Data the envelope is bound to but does not hold, such as a file's key, so it cannot be moved to another.</summary>
    public ReadOnlyMemory<byte> AssociatedData { get; init; }

    /// <summary>
    /// A secret mixed into the content key with the ML-KEM shared secret (hybrid), such as <c>Storage:Encryption:Key</c>.
    /// Empty for none. The envelope records only whether there was one.
    /// </summary>
    public ReadOnlyMemory<byte> AdditionalKey { get; init; }
}
