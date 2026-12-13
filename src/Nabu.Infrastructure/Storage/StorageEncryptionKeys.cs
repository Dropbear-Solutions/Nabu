using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Storage;

/// <summary>
/// SEC-10: the keys that seal stored files and the Data Protection key ring, read once from <c>Storage:Encryption</c>.
/// The settings are validated at start-up (<see cref="StorageOptions"/>), so a missing or unreadable ML-KEM key stops
/// the server before anything is written.
/// </summary>
public sealed class StorageEncryptionKeys : IDisposable
{
    public StorageEncryptionKeys(IOptions<StorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var encryption = options.Value.Encryption;
        if (!encryption.Enabled || !BlobEncryptionOptions.TryDecodeKey(encryption.Key, out var key))
        {
            return;
        }

        MasterKey = key;
        if (encryption.UsesMlKem)
        {
            MlKem = encryption.LoadMlKemKey();
        }
    }

    /// <summary><c>Storage:Encryption:Key</c>, when encryption at rest is on.</summary>
    public byte[]? MasterKey { get; }

    /// <summary>NFR-09 (ADR 0087): the ML-KEM-768 private key, when one is configured as well.</summary>
    public MLKem? MlKem { get; }

    public void Dispose()
    {
        MlKem?.Dispose();
        if (MasterKey is not null)
        {
            CryptographicOperations.ZeroMemory(MasterKey);
        }
    }
}
