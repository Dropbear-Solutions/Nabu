using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Storage;
using Nabu.UnitTests.Storage;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Security;

/// <summary>
/// SEC-10, NFR-09 (ADR 0087): with an ML-KEM key configured, new Data Protection keys are sealed with it and the
/// key-ring key together; keys sealed before stay readable.
/// </summary>
public sealed class PostQuantumKeyRingTests : IDisposable
{
    private static readonly XElement MasterKey = XElement.Parse("<masterKey><value>c2VjcmV0IGtleSBtYXRlcmlhbA==</value></masterKey>");
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_hybrid_sealed_key_holds_no_trace_of_the_secret_and_needs_both_keys()
    {
        using var mlKem = NewKey();
        using var otherMlKem = NewKey();
        var key = KeyRingEncryption.DeriveKey(RandomNumberGenerator.GetBytes(32));

        var info = new KeyRingXmlEncryptor(key, mlKem).Encrypt(MasterKey);
        var sealedKey = info.EncryptedElement;

        info.DecryptorType.Should().Be<KeyRingXmlDecryptor>();
        sealedKey.Attribute("version")!.Value.Should().Be("2");
        sealedKey.ToString().Should().NotContain("c2VjcmV0").And.NotContain("masterKey");
        KeyRingEncryption.Open(sealedKey, key, mlKem).ToString().Should().Be(MasterKey.ToString());

        var wrongMlKem = () => KeyRingEncryption.Open(sealedKey, key, otherMlKem);
        var wrongKey = () => KeyRingEncryption.Open(sealedKey, KeyRingEncryption.DeriveKey(RandomNumberGenerator.GetBytes(32)), mlKem);
        var noMlKem = () => KeyRingEncryption.Open(sealedKey, key);
        wrongMlKem.Should().Throw<CryptographicException>().WithMessage("*not the one it was encrypted with*");
        wrongKey.Should().Throw<CryptographicException>().WithMessage("*not the one it was encrypted with*");
        noMlKem.Should().Throw<CryptographicException>().WithMessage("*no ML-KEM key is set*Storage:Encryption:MlKemPrivateKeyPath*");
    }

    [Fact]
    public void A_changed_value_or_an_unknown_version_is_refused()
    {
        using var mlKem = NewKey();
        var key = KeyRingEncryption.DeriveKey(RandomNumberGenerator.GetBytes(32));
        var sealedKey = KeyRingEncryption.Seal(MasterKey, key, mlKem);

        var bytes = Convert.FromBase64String(sealedKey.Element("value")!.Value);
        bytes[^1] ^= 1;
        var tampered = new XElement(sealedKey);
        tampered.Element("value")!.Value = Convert.ToBase64String(bytes);
        var openTampered = () => KeyRingEncryption.Open(tampered, key, mlKem);
        openTampered.Should().Throw<CryptographicException>();

        var unknown = new XElement(sealedKey);
        unknown.Attribute("version")!.Value = "3";
        var openUnknown = () => KeyRingEncryption.Open(unknown, key, mlKem);
        openUnknown.Should().Throw<CryptographicException>().WithMessage("*format*");

        var withoutVersion = new XElement(sealedKey);
        withoutVersion.Attribute("version")!.Remove();
        var openAsOld = () => KeyRingEncryption.Open(withoutVersion, key, mlKem);
        openAsOld.Should().Throw<CryptographicException>("a hybrid key cannot pass for an old one");
    }

    [Fact]
    public void The_decryptor_opens_old_and_hybrid_keys_with_the_configured_keys()
    {
        RequireMlKem();
        var storageKey = RandomNumberGenerator.GetBytes(32);
        var keyPath = Path.Combine(_dir.Path, "ml-kem.pem");
        MlKemKeys.WriteNewKeyPair(keyPath, Path.Combine(_dir.Path, "ml-kem.pub.pem"));
        var storage = new StorageOptions
        {
            Encryption = { Enabled = true, Key = Convert.ToBase64String(storageKey), MlKemPrivateKeyPath = keyPath },
        };
        using var services = new ServiceCollection()
            .AddSingleton(Options.Create(storage))
            .AddSingleton<StorageEncryptionKeys>()
            .BuildServiceProvider();
        var keys = services.GetRequiredService<StorageEncryptionKeys>();
        var ringKey = KeyRingEncryption.DeriveKey(storageKey);

        var old = new KeyRingXmlEncryptor(ringKey).Encrypt(MasterKey).EncryptedElement;
        var hybrid = new KeyRingXmlEncryptor(ringKey, keys.MlKem).Encrypt(MasterKey).EncryptedElement;
        var decryptor = new KeyRingXmlDecryptor(services);

        old.Attribute("version").Should().BeNull();
        decryptor.Decrypt(old).ToString().Should().Be(MasterKey.ToString());
        decryptor.Decrypt(hybrid).ToString().Should().Be(MasterKey.ToString());
    }
}
