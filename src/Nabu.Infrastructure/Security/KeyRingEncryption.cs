using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Security;

/// <summary>
/// SEC-10: the Data Protection key ring lives in the database, next to everything it protects (sign-in cookies,
/// server secrets, share-link tokens). When storage encryption is on, each key is sealed with AES-256-GCM under a key
/// derived from <c>Storage:Encryption:Key</c>, so a copy of the database alone unlocks none of them. Keys made
/// before encryption was switched on stay readable and expire as usual (90 days).
/// <para>
/// NFR-09 (ADR 0087): with an ML-KEM-768 key configured as well, each new key is sealed in a
/// <see cref="PostQuantumEnvelope"/> to that key, with the key-ring key mixed in (<c>version="2"</c>), so it stays secret
/// while either holds. Keys sealed before stay readable.
/// </para>
/// </summary>
public static class KeyRingEncryption
{
    internal const string ElementName = "nabuEncryptedKey";

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const string VersionAttribute = "version";
    private const string HybridVersion = "2";
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Nabu.DataProtection.KeyRing.v1");
    private const string HybridPurpose = "Nabu.DataProtection.KeyRing.v2";

    /// <summary>The key-ring key derived from the 32-byte storage encryption key.</summary>
    internal static byte[] DeriveKey(byte[] storageKey) => HKDF.DeriveKey(HashAlgorithmName.SHA256, storageKey, 32, salt: null, info: Purpose);

    internal static XElement Seal(XElement plaintextElement, byte[] key)
    {
        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var sealedValue = new byte[NonceSize + TagSize + plaintext.Length];
        var nonce = sealedValue.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plaintext, sealedValue.AsSpan(NonceSize + TagSize), sealedValue.AsSpan(NonceSize, TagSize), Purpose);
        }

        CryptographicOperations.ZeroMemory(plaintext);
        return new XElement(
            ElementName,
            new XComment(" Encrypted with a key derived from Storage:Encryption:Key (AES-256-GCM). "),
            new XElement("value", Convert.ToBase64String(sealedValue)));
    }

    /// <summary>Seals with ML-KEM as well when <paramref name="mlKem"/> is given (version 2), else as above.</summary>
    internal static XElement Seal(XElement plaintextElement, byte[] key, MLKem? mlKem)
    {
        if (mlKem is null)
        {
            return Seal(plaintextElement, key);
        }

        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        try
        {
            var envelope = PostQuantumEnvelope.Seal(mlKem, plaintext, HybridContext(key));
            return new XElement(
                ElementName,
                new XAttribute(VersionAttribute, HybridVersion),
                new XComment(" Encrypted with keys derived from Storage:Encryption:Key and the ML-KEM key (ML-KEM-768, AES-256-GCM). "),
                new XElement("value", Convert.ToBase64String(envelope)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Whether <paramref name="encryptedElement"/> was sealed with the ML-KEM key as well.</summary>
    internal static bool IsHybrid(XElement encryptedElement) =>
        (string?)encryptedElement.Attribute(VersionAttribute) == HybridVersion;

    internal static XElement Open(XElement encryptedElement, byte[] key) => Open(encryptedElement, key, mlKem: null);

    /// <summary>Opens a key sealed by either <c>Seal</c>; one sealed with ML-KEM needs <paramref name="mlKem"/>.</summary>
    internal static XElement Open(XElement encryptedElement, byte[] key, MLKem? mlKem)
    {
        var value = encryptedElement.Element("value")?.Value
            ?? throw new CryptographicException("The encrypted Data Protection key has no value.");
        var sealedValue = Convert.FromBase64String(value);
        if (encryptedElement.Attribute(VersionAttribute) is not null)
        {
            return OpenHybrid(encryptedElement, sealedValue, key, mlKem);
        }

        if (sealedValue.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("The encrypted Data Protection key is too short.");
        }

        var plaintext = new byte[sealedValue.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(sealedValue.AsSpan(0, NonceSize), sealedValue.AsSpan(NonceSize + TagSize), sealedValue.AsSpan(NonceSize, TagSize), plaintext, Purpose);
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException(
                "A Data Protection key could not be decrypted: Storage:Encryption:Key is not the key it was encrypted with.", ex);
        }

        return Parse(plaintext);
    }

    private static XElement OpenHybrid(XElement encryptedElement, byte[] sealedValue, byte[] key, MLKem? mlKem)
    {
        if (!IsHybrid(encryptedElement))
        {
            throw new CryptographicException("The encrypted Data Protection key is in a format this version of Nabu does not know.");
        }

        if (mlKem is null)
        {
            throw new CryptographicException(
                "A Data Protection key is encrypted with an ML-KEM key as well as Storage:Encryption:Key, but no ML-KEM key is set. " +
                "Set Storage:Encryption:MlKemPrivateKeyPath to the key that was in use.");
        }

        byte[] plaintext;
        try
        {
            plaintext = PostQuantumEnvelope.Open(mlKem, sealedValue, HybridContext(key));
        }
        catch (CryptographicException ex)
        {
            throw new CryptographicException(
                "A Data Protection key could not be decrypted: Storage:Encryption:Key or the ML-KEM key is not the one it was encrypted with.", ex);
        }

        return Parse(plaintext);
    }

    private static XElement Parse(byte[] plaintext)
    {
        try
        {
            return XElement.Parse(Encoding.UTF8.GetString(plaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static PostQuantumEnvelopeContext HybridContext(byte[] key) => new(HybridPurpose) { AdditionalKey = key };
}

/// <summary>
/// Seals new Data Protection keys (see <see cref="KeyRingEncryption"/>), with the ML-KEM key as well when there is one
/// (NFR-09).
/// </summary>
public sealed class KeyRingXmlEncryptor(byte[] key, MLKem? mlKem = null) : IXmlEncryptor
{
    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        ArgumentNullException.ThrowIfNull(plaintextElement);
        return new EncryptedXmlInfo(KeyRingEncryption.Seal(plaintextElement, key, mlKem), typeof(KeyRingXmlDecryptor));
    }
}

/// <summary>
/// Opens Data Protection keys sealed by <see cref="KeyRingXmlEncryptor"/>. Data Protection creates it by type name
/// with the service provider, so it reads the storage key from the settings and the ML-KEM key from
/// <see cref="StorageEncryptionKeys"/>.
/// </summary>
public sealed class KeyRingXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement)
    {
        ArgumentNullException.ThrowIfNull(encryptedElement);
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        if (!BlobEncryptionOptions.TryDecodeKey(storage.Encryption.Key, out var storageKey))
        {
            throw new CryptographicException(
                "A Data Protection key is encrypted with Storage:Encryption:Key, but no valid key is set. Restore the key that was in use.");
        }

        // NFR-09: only a key sealed with ML-KEM needs it, so keys sealed before it was configured open without loading it.
        var mlKem = KeyRingEncryption.IsHybrid(encryptedElement) ? services.GetRequiredService<StorageEncryptionKeys>().MlKem : null;
        return KeyRingEncryption.Open(encryptedElement, KeyRingEncryption.DeriveKey(storageKey), mlKem);
    }
}
