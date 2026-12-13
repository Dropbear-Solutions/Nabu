using System.Security.Cryptography;
using Nabu.Infrastructure.Security;

// The tests make keys in other forms with the PKCS#8 and SubjectPublicKeyInfo methods, which .NET 10 marks as for
// evaluation (SYSLIB5006); see MlKemKeys.
#pragma warning disable SYSLIB5006
using Nabu.UnitTests.Storage;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Security;

/// <summary>NFR-09 (ADR 0087): ML-KEM-768 key pairs in PEM files.</summary>
public sealed class PostQuantumKeyFileTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private string PrivatePath => Path.Combine(_dir.Path, "ml-kem-private.pem");

    private string PublicPath => Path.Combine(_dir.Path, "ml-kem-public.pem");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_new_pair_is_PKCS8_and_SubjectPublicKeyInfo_PEM_that_seal_and_open_together()
    {
        RequireMlKem();
        MlKemKeys.WriteNewKeyPair(PrivatePath, PublicPath);

        File.ReadAllText(PrivatePath).Should().StartWith("-----BEGIN PRIVATE KEY-----").And.EndWith("-----END PRIVATE KEY-----\n");
        File.ReadAllText(PublicPath).Should().StartWith("-----BEGIN PUBLIC KEY-----").And.EndWith("-----END PUBLIC KEY-----\n");

        using var publicKey = MlKemKeys.ReadPublicKey(PublicPath);
        using var privateKey = MlKemKeys.ReadPrivateKey(PrivatePath);
        var context = new PostQuantumEnvelopeContext("Nabu.Tests");
        var envelope = PostQuantumEnvelope.Seal(publicKey, "backup"u8, context);
        PostQuantumEnvelope.Open(privateKey, envelope, context).Should().Equal("backup"u8.ToArray());
        privateKey.ExportEncapsulationKey().Should().Equal(publicKey.ExportEncapsulationKey());
    }

    [Fact]
    public void The_private_key_file_is_for_its_owner_only()
    {
        RequireMlKem();
        Assert.SkipWhen(OperatingSystem.IsWindows(), "File modes are a Unix matter; on Windows the folder's permissions apply.");
        MlKemKeys.WriteNewKeyPair(PrivatePath, PublicPath);

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(PrivatePath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(PublicPath).HasFlag(UnixFileMode.OtherRead).Should().BeTrue("anyone may read the public key");
        }
    }

    [Fact]
    public void Existing_files_are_never_overwritten()
    {
        RequireMlKem();
        File.WriteAllText(PublicPath, "keep me");

        var write = () => MlKemKeys.WriteNewKeyPair(PrivatePath, PublicPath);

        write.Should().Throw<IOException>().WithMessage($"{PublicPath} already exists*never overwrites*");
        File.ReadAllText(PublicPath).Should().Be("keep me");
        File.Exists(PrivatePath).Should().BeFalse("nothing is written unless both files can be");

        File.Delete(PublicPath);
        MlKemKeys.WriteNewKeyPair(PrivatePath, PublicPath);
        var before = File.ReadAllText(PrivatePath);
        var again = () => MlKemKeys.WriteNewKeyPair(PrivatePath, Path.Combine(_dir.Path, "other-public.pem"));
        again.Should().Throw<IOException>();
        File.ReadAllText(PrivatePath).Should().Be(before);
    }

    [Fact]
    public void One_file_cannot_hold_both_keys()
    {
        RequireMlKem();
        var write = () => MlKemKeys.WriteNewKeyPair(PrivatePath, PrivatePath);
        write.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void The_private_key_also_reads_as_base64_on_one_line()
    {
        using var key = NewKey();
        var pem = key.ExportPkcs8PrivateKeyPem();
        var oneLine = string.Concat(pem.Split('\n').Where(line => !line.StartsWith("-----", StringComparison.Ordinal)));

        using var fromPem = MlKemKeys.ImportPrivateKey(pem);
        using var fromBase64 = MlKemKeys.ImportPrivateKey(oneLine);

        fromPem.ExportEncapsulationKey().Should().Equal(key.ExportEncapsulationKey());
        fromBase64.ExportEncapsulationKey().Should().Equal(key.ExportEncapsulationKey());
    }

    [Fact]
    public void A_public_key_or_anything_else_is_refused_without_repeating_it()
    {
        using var key = NewKey();

        var publicKey = () => MlKemKeys.ImportPrivateKey(key.ExportSubjectPublicKeyInfoPem());
        publicKey.Should().Throw<CryptographicException>().WithMessage("*public key*needs the private key*");

        var notBase64 = () => MlKemKeys.ImportPrivateKey("not a key at all");
        notBase64.Should().Throw<CryptographicException>().Which.Message.Should().NotContain("not a key at all");

        using var rsa = RSA.Create(2048);
        var rsaKey = () => MlKemKeys.ImportPrivateKey(rsa.ExportPkcs8PrivateKeyPem());
        rsaKey.Should().Throw<CryptographicException>().WithMessage("*not an ML-KEM-768 private key*");

        using var small = MLKem.GenerateKey(MLKemAlgorithm.MLKem512);
        var otherSet = () => MlKemKeys.ImportPrivateKey(small.ExportPkcs8PrivateKeyPem());
        otherSet.Should().Throw<CryptographicException>().WithMessage("*ML-KEM-512*");

        var encrypted = () => MlKemKeys.ImportPrivateKey(
            key.ExportEncryptedPkcs8PrivateKeyPem("password", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000)));
        encrypted.Should().Throw<CryptographicException>().WithMessage("*unencrypted*");
    }
}
