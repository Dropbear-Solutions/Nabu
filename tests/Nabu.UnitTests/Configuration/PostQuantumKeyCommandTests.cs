using System.Security.Cryptography;
using Nabu.Infrastructure.Security;
using Nabu.UnitTests.Storage;
using Nabu.Web.Configuration;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Configuration;

/// <summary>NFR-09 (ADR 0087): <c>nabu keys new-ml-kem &lt;private-key-file&gt; &lt;public-key-file&gt;</c>.</summary>
public sealed class PostQuantumKeyCommandTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private string PrivatePath => Path.Combine(_dir.Path, "ml-kem-private.pem");

    private string PublicPath => Path.Combine(_dir.Path, "ml-kem-public.pem");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Writes_a_key_pair_and_prints_no_key_material()
    {
        RequireMlKem();
        using var output = new StringWriter();

        var exit = await KeyCommands.NewMlKemAsync([PrivatePath, PublicPath], output);

        exit.Should().Be(KeyCommands.Done);
        using var key = MlKemKeys.ReadPrivateKey(PrivatePath);
        using var publicKey = MlKemKeys.ReadPublicKey(PublicPath);
        key.ExportEncapsulationKey().Should().Equal(publicKey.ExportEncapsulationKey());
        output.ToString().Should().Contain($"Wrote a new ML-KEM-768 private key to {PrivatePath}")
            .And.Contain("Storage__Encryption__MlKemPrivateKeyPath")
            .And.Contain("Keep a copy of the private key")
            .And.NotContain("BEGIN")
            .And.NotContain(File.ReadAllLines(PrivatePath)[1])
            .And.NotContain(File.ReadAllLines(PublicPath)[1]);
    }

    [Fact]
    public async Task Refuses_to_overwrite_a_key()
    {
        RequireMlKem();
        await File.WriteAllTextAsync(PrivatePath, "the key in use", TestContext.Current.CancellationToken);
        using var output = new StringWriter();

        var exit = await KeyCommands.NewMlKemAsync([PrivatePath, PublicPath], output);

        exit.Should().Be(KeyCommands.Failed);
        output.ToString().Should().Contain("already exists").And.Contain("never overwrites");
        (await File.ReadAllTextAsync(PrivatePath, TestContext.Current.CancellationToken)).Should().Be("the key in use");
        File.Exists(PublicPath).Should().BeFalse();
    }

    [Theory]
    [InlineData]
    [InlineData("only-one.pem")]
    [InlineData("a.pem", "b.pem", "c.pem")]
    [InlineData("--force", "b.pem")]
    public async Task Shows_its_usage_for_other_arguments(params string[] args)
    {
        using var output = new StringWriter();

        var exit = await KeyCommands.NewMlKemAsync(args, output);

        exit.Should().Be(KeyCommands.Usage);
        output.ToString().Should().StartWith("Usage: keys new-ml-kem <private-key-file> <public-key-file>");
        Directory.EnumerateFileSystemEntries(_dir.Path).Should().BeEmpty();
    }
}

/// <summary>
/// NFR-09 (ADR 0087): where ML-KEM is not supported (OpenSSL older than 3.5), the command and the settings say so
/// clearly. These run on such a system and skip elsewhere.
/// </summary>
public sealed class PostQuantumUnsupportedSystemTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task The_command_says_ML_KEM_is_not_supported_and_writes_nothing()
    {
        Assert.SkipWhen(MLKem.IsSupported, "ML-KEM is supported here; this test is for systems without it.");
        using var output = new StringWriter();

        var exit = await KeyCommands.NewMlKemAsync([Path.Combine(_dir.Path, "a.pem"), Path.Combine(_dir.Path, "b.pem")], output);

        exit.Should().Be(KeyCommands.NotSupported);
        output.ToString().Should().Contain("ML-KEM (post-quantum encryption) is not supported on this system").And.Contain("OpenSSL 3.5");
        Directory.EnumerateFileSystemEntries(_dir.Path).Should().BeEmpty();
    }

    [Fact]
    public void The_server_refuses_to_start_with_an_ML_KEM_key_it_cannot_use()
    {
        Assert.SkipWhen(MLKem.IsSupported, "ML-KEM is supported here; this test is for systems without it.");
        var options = new Nabu.Infrastructure.Storage.StorageOptions
        {
            Encryption = { Enabled = true, Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), MlKemPrivateKeyPath = "/run/secrets/ml-kem.pem" },
        };
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();

        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(options, new(options), results, validateAllProperties: true).Should().BeFalse();

        results.Should().ContainSingle().Which.ErrorMessage.Should()
            .StartWith("Storage:Encryption:MlKemPrivateKeyPath is set, but ML-KEM (post-quantum encryption) is not supported on this system")
            .And.Contain("run Nabu where ML-KEM is supported");
    }
}
