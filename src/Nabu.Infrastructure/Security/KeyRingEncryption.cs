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
/// </summary>
public static class KeyRingEncryption
{
    internal const string ElementName = "nabuEncryptedKey";

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Nabu.DataProtection.KeyRing.v1");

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

    internal static XElement Open(XElement encryptedElement, byte[] key)
    {
        var value = encryptedElement.Element("value")?.Value
            ?? throw new CryptographicException("The encrypted Data Protection key has no value.");
        var sealedValue = Convert.FromBase64String(value);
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

        try
        {
            return XElement.Parse(Encoding.UTF8.GetString(plaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}

/// <summary>Seals new Data Protection keys (see <see cref="KeyRingEncryption"/>).</summary>
public sealed class KeyRingXmlEncryptor(byte[] key) : IXmlEncryptor
{
    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        ArgumentNullException.ThrowIfNull(plaintextElement);
        return new EncryptedXmlInfo(KeyRingEncryption.Seal(plaintextElement, key), typeof(KeyRingXmlDecryptor));
    }
}

/// <summary>
/// Opens Data Protection keys sealed by <see cref="KeyRingXmlEncryptor"/>. Data Protection creates it by type name
/// with the service provider, so it reads the storage key from the settings.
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

        return KeyRingEncryption.Open(encryptedElement, KeyRingEncryption.DeriveKey(storageKey));
    }
}
