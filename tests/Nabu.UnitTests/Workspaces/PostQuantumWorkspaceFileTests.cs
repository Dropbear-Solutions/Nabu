using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Workspaces;
using Nabu.UnitTests.Storage;
using Nabu.Web.Configuration;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Workspaces;

/// <summary>
/// EXP-08, NFR-09 (ADR 0087): a workspace file sealed to an ML-KEM public key as it is written, and opened again with
/// its private key into a zip the importer reads as any other.
/// </summary>
public sealed class PostQuantumWorkspaceFileTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task A_zip_written_through_the_seal_opens_again_as_the_same_zip()
    {
        using var key = NewKey();
        using var publicKey = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, key.ExportEncapsulationKey());
        var big = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
        using var sealedFile = new MemoryStream();

        var written = await SealedWorkspaceFile.SealAsync(publicKey, sealedFile, output => WriteZipAsync(output, big), Ct);

        written.Should().Be(2);
        sealedFile.Position = 0;
        SealedWorkspaceFile.IsSealed(sealedFile).Should().BeTrue();
        sealedFile.Position.Should().Be(0);
        await using var opened = await SealedWorkspaceFile.OpenAsync(key, sealedFile, Ct);
        using var zip = new ZipArchive(opened, ZipArchiveMode.Read);
        zip.Entries.Select(e => e.FullName).Should().Equal("manifest.json", "images/big.bin");
        using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open());
        (await reader.ReadToEndAsync(Ct)).Should().Be("{\"format\":\"nabu-workspace\"}");
        await using var image = zip.GetEntry("images/big.bin")!.Open();
        using var copy = new MemoryStream();
        await image.CopyToAsync(copy, Ct);
        copy.ToArray().Should().Equal(big);
    }

    [Fact]
    public async Task A_plain_zip_is_not_sealed()
    {
        using var plain = new MemoryStream();
        await WriteZipAsync(plain, [1, 2, 3]);
        plain.Position = 0;

        SealedWorkspaceFile.IsSealed(plain).Should().BeFalse();
        SealedWorkspaceFile.IsSealed(new MemoryStream([0x4E, 0x50])).Should().BeFalse("too short");
    }

    [Fact]
    public async Task Another_key_or_a_changed_byte_does_not_open()
    {
        using var key = NewKey();
        using var other = NewKey();
        using var sealedFile = new MemoryStream();
        await SealedWorkspaceFile.SealAsync(key, sealedFile, output => WriteZipAsync(output, [1, 2, 3]), Ct);
        var bytes = sealedFile.ToArray();

        var wrongKey = () => SealedWorkspaceFile.OpenAsync(other, new MemoryStream(bytes), Ct);
        bytes[^5] ^= 1;
        var changed = () => SealedWorkspaceFile.OpenAsync(key, new MemoryStream(bytes), Ct);

        (await wrongKey.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain($"does not open with this ML-KEM key (its public key has SHA-256 {MlKemKeys.PublicKeySha256(other)})");
        await changed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*sealed to another key, or it was changed*");
    }

    [Fact]
    public async Task A_failed_export_fails_the_sealing_with_its_own_error()
    {
        using var key = NewKey();
        using var sealedFile = new MemoryStream();

        var seal = () => SealedWorkspaceFile.SealAsync<int>(key, sealedFile, async output =>
        {
            await output.WriteAsync(new byte[100_000], Ct);
            throw new InvalidOperationException("There is no such workspace.");
        }, Ct);

        await seal.Should().ThrowAsync<InvalidOperationException>().WithMessage("There is no such workspace.");
    }

    [Fact]
    public async Task Import_of_a_sealed_file_says_a_key_is_needed_and_refuses_another()
    {
        using var key = NewKey();
        using var other = NewKey();
        var file = Path.Combine(_dir.Path, "acme.nabu-workspace.zip");
        await using (var stream = File.Create(file))
        {
            await SealedWorkspaceFile.SealAsync(key, stream, output => WriteZipAsync(output, [1, 2, 3]), Ct);
        }

        var otherPrivate = Path.Combine(_dir.Path, "other.pem");
        MlKemKeys.WriteNewKeyPair(otherPrivate, Path.Combine(_dir.Path, "other-public.pem"));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var withoutKey = new StringWriter();
        using var wrongKey = new StringWriter();

        (await WorkspaceCommands.ImportAsync(services, ["workspace", "import", file, "--owner", "olive@example.com"], withoutKey)).Should().Be(WorkspaceCommands.Failed);
        (await WorkspaceCommands.ImportAsync(services, ["workspace", "import", file, "--owner", "olive@example.com", "--ml-kem-private-key", otherPrivate], wrongKey)).Should().Be(WorkspaceCommands.Failed);

        withoutKey.ToString().Should().Contain("is sealed with ML-KEM").And.Contain("--ml-kem-private-key <file>").And.Contain("Nothing was imported");
        wrongKey.ToString().Should().Contain("The import failed, and nothing was imported: The workspace file does not open with this ML-KEM key");
        Directory.GetFiles(Path.GetTempPath(), "nabu-workspace-*.zip").Should().BeEmpty("the opened copy is deleted");
    }

    /// <summary>A zip written as the exporter writes it, to a stream that may not seek.</summary>
    private static async Task<int> WriteZipAsync(Stream output, byte[] image)
    {
        // Disposed synchronously, as the exporter's is: the central directory is written then.
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        await using (var manifest = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
        {
            await manifest.WriteAsync("{\"format\":\"nabu-workspace\"}");
        }

        await using (var entry = zip.CreateEntry("images/big.bin").Open())
        {
            await entry.WriteAsync(image, Ct);
        }

        return 2;
    }
}
