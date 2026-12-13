using System.Security.Cryptography;
using System.Text;

namespace Nabu.Infrastructure.Security;

/// <summary>
/// SEC-10, NFR-09 (ADR 0087): ML-KEM-768 key pairs for <see cref="PostQuantumEnvelope"/>. The private key is PKCS#8 in
/// PEM (<c>-----BEGIN PRIVATE KEY-----</c>, the 64-byte seed form), the public key SubjectPublicKeyInfo in PEM
/// (<c>-----BEGIN PUBLIC KEY-----</c>), as OpenSSL 3.5 writes them. Nothing here logs or prints key material.
/// </summary>
public static class MlKemKeys
{
    /// <summary>Said whenever ML-KEM is needed but this system cannot do it.</summary>
    public const string NotSupportedMessage =
        "ML-KEM (post-quantum encryption) is not supported on this system. It needs OpenSSL 3.5 or later on Linux (the " +
        "Nabu Docker image has it), or a version of Windows with ML-KEM in its cryptography API (current Windows 11 and " +
        "Windows Server 2025 updates).";

    private const string PrivateKeyLabel = "PRIVATE KEY";
    private const string PublicKeyLabel = "PUBLIC KEY";

    /// <summary>
    /// Writes a new key pair: the private key readable and writable by the current user only (on Linux and macOS), the
    /// public key readable by anyone. Never overwrites a file: throws an <see cref="IOException"/> if either exists.
    /// </summary>
    public static void WriteNewKeyPair(string privateKeyPath, string publicKeyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPath);
        if (!MLKem.IsSupported)
        {
            throw new PlatformNotSupportedException(NotSupportedMessage);
        }

        if (string.Equals(Path.GetFullPath(privateKeyPath), Path.GetFullPath(publicKeyPath), StringComparison.Ordinal))
        {
            throw new ArgumentException("The private key and the public key need two different files.", nameof(publicKeyPath));
        }

        foreach (var path in new[] { privateKeyPath, publicKeyPath })
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                throw new IOException($"{path} already exists. Nabu never overwrites a key: choose another name, or move the old file away first.");
            }
        }

        using var key = MLKem.GenerateKey(PostQuantumEnvelope.Algorithm);
        var privateKey = ExportPkcs8(key);
        var privatePem = PemEncoding.Write(PrivateKeyLabel, privateKey);
        try
        {
            WriteNew(privateKeyPath, privatePem, ownerOnly: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
            Array.Clear(privatePem);
        }

        try
        {
            WriteNew(publicKeyPath, PemEncoding.Write(PublicKeyLabel, ExportSubjectPublicKeyInfo(key)), ownerOnly: false);
        }
        catch
        {
            // Half a pair is no use, and the private key should not lie about without its public key.
            File.Delete(privateKeyPath);
            throw;
        }
    }

    /// <summary>
    /// Reads an ML-KEM-768 private key: PKCS#8 PEM, or the base64 between its BEGIN and END lines on one line (for an
    /// environment variable). Throws a <see cref="CryptographicException"/> that does not repeat the text if it is not one.
    /// </summary>
    public static MLKem ImportPrivateKey(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!MLKem.IsSupported)
        {
            throw new PlatformNotSupportedException(NotSupportedMessage);
        }

        byte[] der;
        if (text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            if (!PemEncoding.TryFind(text, out var fields))
            {
                throw new CryptographicException("The ML-KEM private key is not valid PEM.");
            }

            var label = text.AsSpan()[fields.Label];
            if (!label.SequenceEqual(PrivateKeyLabel))
            {
                throw new CryptographicException(label.SequenceEqual(PublicKeyLabel)
                    ? "This is the ML-KEM public key; Nabu needs the private key (-----BEGIN PRIVATE KEY-----)."
                    : $"The ML-KEM private key must be an unencrypted PKCS#8 private key (-----BEGIN {PrivateKeyLabel}-----), not {label}.");
            }

            der = new byte[fields.DecodedDataLength];
            if (!Convert.TryFromBase64Chars(text.AsSpan()[fields.Base64Data], der, out _))
            {
                throw new CryptographicException("The ML-KEM private key is not valid PEM.");
            }
        }
        else
        {
            try
            {
                der = Convert.FromBase64String(text.Trim());
            }
            catch (FormatException)
            {
                throw new CryptographicException("The ML-KEM private key is neither PEM nor base64.");
            }
        }

        MLKem key;
        try
        {
            key = ImportPkcs8(der);
        }
        catch (CryptographicException ex)
        {
            throw new CryptographicException("The text is not an ML-KEM-768 private key (PKCS#8).", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(der);
        }

        return CheckAlgorithm(key, "The private key");
    }

    /// <summary>Reads the private key in <paramref name="path"/> (see <see cref="ImportPrivateKey"/>).</summary>
    public static MLKem ReadPrivateKey(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ImportPrivateKey(File.ReadAllText(path));
    }

    /// <summary>Reads a public key (SubjectPublicKeyInfo PEM), to seal to someone who keeps the private key elsewhere.</summary>
    public static MLKem ReadPublicKey(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!MLKem.IsSupported)
        {
            throw new PlatformNotSupportedException(NotSupportedMessage);
        }

        var text = File.ReadAllText(path);
        if (!PemEncoding.TryFind(text, out var fields) || !text.AsSpan()[fields.Label].SequenceEqual(PublicKeyLabel))
        {
            throw new CryptographicException(text.AsSpan()[fields.Label].SequenceEqual(PrivateKeyLabel)
                ? $"{path} holds an ML-KEM private key. Give the public key (-----BEGIN {PublicKeyLabel}-----) instead, and keep the private key off this server."
                : $"{path} is not an ML-KEM public key (-----BEGIN {PublicKeyLabel}-----).");
        }

        MLKem key;
        try
        {
            key = ImportSubjectPublicKeyInfo(Convert.FromBase64String(text[fields.Base64Data]));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new CryptographicException($"{path} is not an ML-KEM-768 public key.", ex);
        }

        return CheckAlgorithm(key, path);
    }

    /// <summary>
    /// The SHA-256 of the key's public key (SubjectPublicKeyInfo DER), in lower-case hex: names a key pair without
    /// revealing anything, so a sealed file can say which private key opens it. The same for the private key and its
    /// public key.
    /// </summary>
    public static string PublicKeySha256(MLKem key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Convert.ToHexStringLower(SHA256.HashData(ExportSubjectPublicKeyInfo(key)));
    }

    private static MLKem CheckAlgorithm(MLKem key, string what)
    {
        var algorithm = key.Algorithm;
        if (algorithm == PostQuantumEnvelope.Algorithm)
        {
            return key;
        }

        key.Dispose();
        throw new CryptographicException($"{what} is {algorithm.Name}; Nabu uses {PostQuantumEnvelope.Algorithm.Name}.");
    }

    // The PKCS#8 and SubjectPublicKeyInfo forms of ML-KEM keys are marked for evaluation (SYSLIB5006) in .NET 10, as the
    // IETF format was not final when it shipped. They are the forms OpenSSL 3.5 reads and writes; the key itself (FIPS
    // 203) is not in doubt. Only these four calls are exempt.
#pragma warning disable SYSLIB5006
    private static byte[] ExportPkcs8(MLKem key) => key.ExportPkcs8PrivateKey();

    private static byte[] ExportSubjectPublicKeyInfo(MLKem key) => key.ExportSubjectPublicKeyInfo();

    private static MLKem ImportPkcs8(byte[] der) => MLKem.ImportPkcs8PrivateKey(der);

    private static MLKem ImportSubjectPublicKeyInfo(byte[] der) => MLKem.ImportSubjectPublicKeyInfo(der);
#pragma warning restore SYSLIB5006

    private static void WriteNew(string path, char[] pem, bool ownerOnly)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (ownerOnly && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var bytes = Encoding.ASCII.GetBytes(pem);
        try
        {
            using var stream = new FileStream(path, options);
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
