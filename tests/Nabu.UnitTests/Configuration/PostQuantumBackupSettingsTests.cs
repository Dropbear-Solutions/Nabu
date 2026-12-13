using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Security;
using Nabu.UnitTests.Storage;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Configuration;

/// <summary>NFR-09 (ADR 0087): the ML-KEM keys under Backup: the public key that seals, the private key that opens.</summary>
public sealed class PostQuantumBackupSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private string PrivatePath => Path.Combine(_dir.Path, "ml-kem-private.pem");

    private string PublicPath => Path.Combine(_dir.Path, "ml-kem-public.pem");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void The_public_key_seals_and_its_private_key_opens_by_file_text_or_option()
    {
        RequireMlKem();
        MlKemKeys.WriteNewKeyPair(PrivatePath, PublicPath);

        using var publicKey = new BackupOptions { MlKemPublicKeyPath = PublicPath }.LoadPublicKey();
        using var fromSetting = new BackupOptions { MlKemPrivateKeyPath = PrivatePath }.LoadPrivateKey(null);
        using var fromText = new BackupOptions { MlKemPrivateKey = File.ReadAllText(PrivatePath) }.LoadPrivateKey(null);
        using var fromOption = new BackupOptions { MlKemPrivateKeyPath = Path.Combine(_dir.Path, "lost.pem"), MlKemPrivateKey = "ignored" }.LoadPrivateKey(PrivatePath);

        var expected = MlKemKeys.PublicKeySha256(publicKey);
        expected.Should().MatchRegex("^[0-9a-f]{64}$");
        new[] { fromSetting, fromText, fromOption }.Select(k => MlKemKeys.PublicKeySha256(k!)).Should().AllBe(expected);
    }

    [Fact]
    public void The_private_key_in_place_of_the_public_key_is_refused()
    {
        RequireMlKem();
        MlKemKeys.WriteNewKeyPair(PrivatePath, PublicPath);

        var load = () => new BackupOptions { MlKemPublicKeyPath = PrivatePath }.LoadPublicKey();

        load.Should().Throw<InvalidOperationException>().WithMessage("Backup:MlKemPublicKeyPath is not usable: *holds an ML-KEM private key*keep the private key off this server.");
    }

    [Fact]
    public void A_missing_or_wrong_private_key_says_which_setting_without_repeating_it()
    {
        RequireMlKem();
        MlKemKeys.WriteNewKeyPair(PrivatePath, PublicPath);
        var missing = Path.Combine(_dir.Path, "lost.pem");

        var fromOption = () => new BackupOptions().LoadPrivateKey(missing);
        var publicInstead = () => new BackupOptions { MlKemPrivateKeyPath = PublicPath }.LoadPrivateKey(null);
        var garbage = () => new BackupOptions { MlKemPrivateKey = "c2VjcmV0" }.LoadPrivateKey(null);

        fromOption.Should().Throw<InvalidOperationException>().WithMessage($"--ml-kem-private-key is '{missing}', but there is no such file.");
        publicInstead.Should().Throw<InvalidOperationException>().WithMessage("Backup:MlKemPrivateKeyPath is not usable: *public key*");
        garbage.Should().Throw<InvalidOperationException>().Which.Message.Should().StartWith("Backup:MlKemPrivateKey is not usable").And.NotContain("c2VjcmV0");
    }
}
