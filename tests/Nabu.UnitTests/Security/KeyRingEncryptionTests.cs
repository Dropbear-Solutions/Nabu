using System.Security.Cryptography;
using System.Xml.Linq;
using Nabu.Infrastructure.Security;

namespace Nabu.UnitTests.Security;

/// <summary>SEC-10: Data Protection keys are sealed with a key derived from the storage encryption key.</summary>
public sealed class KeyRingEncryptionTests
{
    private static readonly XElement MasterKey = XElement.Parse("<masterKey><value>c2VjcmV0IGtleSBtYXRlcmlhbA==</value></masterKey>");

    [Fact]
    public void A_sealed_key_holds_no_trace_of_the_secret_and_opens_with_the_same_key()
    {
        var key = KeyRingEncryption.DeriveKey(RandomNumberGenerator.GetBytes(32));
        var info = new KeyRingXmlEncryptor(key).Encrypt(MasterKey);

        info.DecryptorType.Should().Be<KeyRingXmlDecryptor>();
        info.EncryptedElement.ToString().Should().NotContain("c2VjcmV0").And.NotContain("masterKey");
        KeyRingEncryption.Open(info.EncryptedElement, key).ToString().Should().Be(MasterKey.ToString());
    }

    [Fact]
    public void Sealing_twice_gives_different_ciphertext()
    {
        var key = KeyRingEncryption.DeriveKey(RandomNumberGenerator.GetBytes(32));
        KeyRingEncryption.Seal(MasterKey, key).ToString().Should().NotBe(KeyRingEncryption.Seal(MasterKey, key).ToString());
    }

    [Fact]
    public void A_wrong_key_or_a_changed_value_is_refused()
    {
        var key = KeyRingEncryption.DeriveKey(RandomNumberGenerator.GetBytes(32));
        var sealedKey = KeyRingEncryption.Seal(MasterKey, key);

        var wrongKey = () => KeyRingEncryption.Open(sealedKey, KeyRingEncryption.DeriveKey(RandomNumberGenerator.GetBytes(32)));
        wrongKey.Should().Throw<CryptographicException>().WithMessage("*Storage:Encryption:Key is not the key it was encrypted with*");

        var bytes = Convert.FromBase64String(sealedKey.Element("value")!.Value);
        bytes[^1] ^= 1;
        sealedKey.Element("value")!.Value = Convert.ToBase64String(bytes);
        var tampered = () => KeyRingEncryption.Open(sealedKey, key);
        tampered.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void The_key_ring_key_is_not_the_storage_key()
    {
        var storageKey = RandomNumberGenerator.GetBytes(32);
        KeyRingEncryption.DeriveKey(storageKey).Should().HaveCount(32).And.NotEqual(storageKey);
        KeyRingEncryption.DeriveKey(storageKey).Should().Equal(KeyRingEncryption.DeriveKey(storageKey));
    }
}
