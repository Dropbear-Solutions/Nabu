using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;
using Nabu.Infrastructure.Security;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-09: the keys that sign and encrypt the tokens issued to the browser extension. They are created once and kept
/// in <see cref="AppSecretStore"/> (protected with Data Protection), so tokens survive restarts and every replica
/// shares them. Loaded at startup, before the first request.
/// </summary>
public sealed class OpenIdKeyRing
{
    public const string SigningSecretName = "openid-signing-key";
    public const string EncryptionSecretName = "openid-encryption-key";

    private RsaSecurityKey? _signing;
    private SymmetricSecurityKey? _encryption;

    public RsaSecurityKey SigningKey => _signing ?? throw NotLoaded();

    public SymmetricSecurityKey EncryptionKey => _encryption ?? throw NotLoaded();

    public async Task InitializeAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<AppSecretStore>();

        var pkcs8 = await secrets.GetOrCreateAsync(SigningSecretName, CreateRsaKey, cancellationToken);
        var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(pkcs8, out _);
        _signing = new RsaSecurityKey(rsa) { KeyId = KeyId(rsa.ExportSubjectPublicKeyInfo()) };

        var encryption = await secrets.GetOrCreateAsync(EncryptionSecretName, 32, cancellationToken);
        _encryption = new SymmetricSecurityKey(encryption) { KeyId = KeyId(SHA256.HashData(encryption)) };
    }

    /// <summary>NFR-09 (ADR 0073, ASVS 11.2.3): 3072 bits, 128-bit security. A key made before v1.0 (2048 bits) stays in use.</summary>
    private static byte[] CreateRsaKey()
    {
        using var rsa = RSA.Create(3072);
        return rsa.ExportPkcs8PrivateKey();
    }

    // A stable, non-secret identifier: a hash of the public key (or of a hash, for the symmetric key).
    private static string KeyId(byte[] material) => Base64UrlEncoder.Encode(SHA256.HashData(material).AsSpan(0, 16).ToArray());

    private static InvalidOperationException NotLoaded() =>
        new("The OpenID Connect keys have not been loaded. InitialiseAsync must run before the first request.");
}
