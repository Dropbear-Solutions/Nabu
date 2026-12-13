using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Core.Storage;
using Nabu.Infrastructure;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Storage;
using Nabu.UnitTests.Storage;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Configuration;

/// <summary>
/// SEC-10, NFR-09 (ADR 0087): the ML-KEM settings under Storage:Encryption, and the server refusing to start when it
/// cannot use them.
/// </summary>
public sealed class PostQuantumStorageSettingsTests : IDisposable
{
    private static readonly string StorageKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private readonly TempDirectory _dir = new();

    private string KeyPath => Path.Combine(_dir.Path, "ml-kem-private.pem");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_readable_key_file_or_the_key_as_text_is_valid()
    {
        RequireMlKem();
        WriteKeyPair();

        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKeyPath = KeyPath }).Should().BeEmpty();
        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKey = File.ReadAllText(KeyPath) }).Should().BeEmpty();
    }

    [Fact]
    public void A_missing_key_file_stops_the_server()
    {
        RequireMlKem();
        var missing = Path.Combine(_dir.Path, "nowhere.pem");

        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKeyPath = missing })
            .Should().ContainSingle().Which.Should().Contain($"'{missing}', but there is no such file. Restore the key file");
    }

    [Fact]
    public void An_unreadable_key_file_stops_the_server()
    {
        RequireMlKem();

        // A folder cannot be read as a file, even by root (the tests may run as root, which reads any file).
        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKeyPath = _dir.Path })
            .Should().ContainSingle().Which.Should().Contain("but the file cannot be read").And.Contain("readable by the user Nabu runs as");
    }

    [Fact]
    public void A_file_without_a_private_key_stops_the_server()
    {
        RequireMlKem();
        WriteKeyPair();
        var publicKey = Path.Combine(_dir.Path, "ml-kem-public.pem");
        var garbage = Path.Combine(_dir.Path, "garbage.pem");
        File.WriteAllText(garbage, "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n");

        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKeyPath = publicKey })
            .Should().ContainSingle().Which.Should().Contain("not usable").And.Contain("public key");
        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKeyPath = garbage })
            .Should().ContainSingle().Which.Should().Contain("not an ML-KEM-768 private key");
        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKey = "c2VjcmV0" })
            .Should().ContainSingle().Which.Should().StartWith("Storage:Encryption:MlKemPrivateKey is not usable").And.NotContain("c2VjcmV0");
    }

    [Fact]
    public void The_ML_KEM_key_needs_storage_encryption_on_and_one_form_only()
    {
        RequireMlKem();
        WriteKeyPair();

        Problems(new BlobEncryptionOptions { MlKemPrivateKeyPath = KeyPath })
            .Should().ContainSingle().Which.Should().Contain("Storage:Encryption:Enabled must be true");
        Problems(new BlobEncryptionOptions { Enabled = true, Key = StorageKey, MlKemPrivateKeyPath = KeyPath, MlKemPrivateKey = File.ReadAllText(KeyPath) })
            .Should().ContainSingle().Which.Should().Contain("not both");
    }

    [Fact]
    public void The_server_refuses_to_start_with_the_message()
    {
        RequireMlKem();
        using var services = Services(new() { ["Storage:Encryption:MlKemPrivateKeyPath"] = Path.Combine(_dir.Path, "lost.pem") });

        var start = () => services.GetRequiredService<IOptions<StorageOptions>>().Value;

        start.Should().Throw<OptionsValidationException>().WithMessage("*there is no such file*");
    }

    [Fact]
    public async Task The_server_seals_new_files_and_key_ring_keys_with_both_keys()
    {
        RequireMlKem();
        WriteKeyPair();
        using var services = Services(new() { ["Storage:Encryption:MlKemPrivateKeyPath"] = KeyPath });

        var store = services.GetRequiredService<IBlobStore>();
        await store.PutAsync("images/s/a.webp", new MemoryStream("SEC-10"u8.ToArray()), Ct);
        var keyRing = services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlEncryptor;

        store.Should().BeOfType<EncryptedBlobStore>();
        (await File.ReadAllBytesAsync(Path.Combine(_dir.Path, "blobs", "images", "s", "a.webp"), Ct)).Take(4).Should().Equal("NBE2"u8.ToArray());
        keyRing!.Encrypt(System.Xml.Linq.XElement.Parse("<key/>")).EncryptedElement.Attribute("version")!.Value.Should().Be("2");
    }

    private void WriteKeyPair() => MlKemKeys.WriteNewKeyPair(KeyPath, Path.Combine(_dir.Path, "ml-kem-public.pem"));

    private static List<string> Problems(BlobEncryptionOptions encryption)
    {
        var options = new StorageOptions { Encryption = encryption };
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return [.. results.Select(r => r.ErrorMessage!)];
    }

    /// <summary>The infrastructure as the server registers it, with encryption at rest on.</summary>
    private ServiceProvider Services(Dictionary<string, string?> settings)
    {
        settings["ConnectionStrings:Default"] = "Server=nowhere.invalid;Database=Nabu";
        settings["PublicBaseUrl"] = "https://nabu.test";
        settings["Storage:LocalDisk:RootPath"] = Path.Combine(_dir.Path, "blobs");
        settings["Storage:Encryption:Enabled"] = "true";
        settings["Storage:Encryption:Key"] = StorageKey;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration);
        services.AddNabuInfrastructure(configuration);
        return services.BuildServiceProvider();
    }
}
