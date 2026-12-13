using System.Security.Cryptography;
using Nabu.Infrastructure.Data;
using Nabu.UnitTests.Storage;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Data;

/// <summary>
/// DEP-09, NFR-09 (ADR 0087): a backup sealed to an ML-KEM public key: each file becomes &lt;file&gt;.npqe, bound to its
/// name, and opens again only with the private key, unchanged and in its own place; one that does not open, and nothing
/// is left opened.
/// </summary>
public sealed class PostQuantumBackupSealingTests : IDisposable
{
    private const string Name = "nabu-20261213-020000";
    private readonly TempDirectory _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder => Path.Combine(_dir.Path, Name);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Seals_every_file_removes_the_plaintext_and_opens_it_again_as_it_was()
    {
        using var key = NewKey();
        using var publicKey = PublicOnly(key);
        var contents = WriteBackup();

        var leftovers = await BackupSealing.SealAsync(publicKey, Files(), NotCalled, Ct);

        leftovers.Any.Should().BeFalse();
        foreach (var file in Files())
        {
            File.Exists(file.Path).Should().BeFalse("the plaintext is removed once sealed");
            var sealedBytes = await File.ReadAllBytesAsync(file.Path + ".npqe", Ct);
            sealedBytes.Take(4).Should().Equal("NPQE"u8.ToArray());
            var plaintext = contents[file.Path];
            if (plaintext.Length > 0)
            {
                Convert.ToHexString(sealedBytes).Should().NotContain(Convert.ToHexString(plaintext, 0, 32), "nothing of the plaintext shows");
            }
        }

        Directory.EnumerateFiles(_dir.Path, "*.partial", SearchOption.AllDirectories).Should().BeEmpty();

        var opened = await BackupSealing.OpenAsync(key, Files(), NotCalled, Ct);

        opened.Problems.Should().BeEmpty();
        opened.Written.Should().BeEquivalentTo(Files().Select(f => f.Path));
        foreach (var file in Files())
        {
            (await File.ReadAllBytesAsync(file.Path, Ct)).Should().Equal(contents[file.Path], file.BoundName);
            File.Exists(file.Path + ".npqe").Should().BeTrue("the sealed files stay");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Bak).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                "SQL Server, another user, reads the database backup");
        }

        (await BackupSealing.RemovePlaintextAsync(opened.Written, NotCalled, Ct)).Any.Should().BeFalse();
        Files().Should().OnlyContain(f => !File.Exists(f.Path));
    }

    [Fact]
    public async Task A_changed_byte_refuses_the_whole_backup_and_leaves_nothing_opened()
    {
        using var key = NewKey();
        using var publicKey = PublicOnly(key);
        WriteBackup();
        await BackupSealing.SealAsync(publicKey, Files(), NotCalled, Ct);
        var changed = Files()[1].Path + ".npqe";
        var bytes = await File.ReadAllBytesAsync(changed, Ct);
        bytes[^20] ^= 1;
        await File.WriteAllBytesAsync(changed, bytes, Ct);

        var opened = await BackupSealing.OpenAsync(key, Files(), NotCalled, Ct);

        opened.Written.Should().BeEmpty();
        opened.Problems.Should().ContainSingle().Which.Should().Be(
            $"{Files()[1].BoundName}.npqe: does not open with this key: it was changed, put in another file's place, or sealed to another key");
        Files().Should().OnlyContain(f => !File.Exists(f.Path), "the files that did open are removed again");
    }

    [Fact]
    public async Task Another_key_opens_nothing()
    {
        using var key = NewKey();
        using var publicKey = PublicOnly(key);
        using var other = NewKey();
        WriteBackup();
        await BackupSealing.SealAsync(publicKey, Files(), NotCalled, Ct);

        var opened = await BackupSealing.OpenAsync(other, Files(), NotCalled, Ct);

        opened.Written.Should().BeEmpty();
        opened.Problems.Should().HaveCount(Files().Count).And.OnlyContain(p => p.Contains("does not open with this key"));
        Files().Should().OnlyContain(f => !File.Exists(f.Path));
    }

    [Fact]
    public async Task A_file_put_in_another_files_place_does_not_open()
    {
        using var key = NewKey();
        using var publicKey = PublicOnly(key);
        WriteBackup();
        await BackupSealing.SealAsync(publicKey, Files(), NotCalled, Ct);
        var (a, b) = (Files()[0].Path + ".npqe", Files()[1].Path + ".npqe");
        File.Move(a, a + ".swap");
        File.Move(b, a);
        File.Move(a + ".swap", b);

        var opened = await BackupSealing.OpenAsync(key, Files(), NotCalled, Ct);

        opened.Problems.Should().HaveCount(2).And.OnlyContain(p => p.Contains("put in another file's place"));
        opened.Written.Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_from_another_backup_does_not_open()
    {
        using var key = NewKey();
        using var publicKey = PublicOnly(key);
        WriteBackup();
        await BackupSealing.SealAsync(publicKey, Files(), NotCalled, Ct);

        // The same file, bound to the name of another backup (as a restore of that backup would ask for it).
        var elsewhere = Files().Select(f => f with { BoundName = f.BoundName.Replace(Name, "nabu-20261212-020000", StringComparison.Ordinal) }).ToList();
        var opened = await BackupSealing.OpenAsync(key, elsewhere, NotCalled, Ct);

        opened.Problems.Should().HaveCount(Files().Count);
    }

    [Fact]
    public async Task A_missing_sealed_file_refuses_the_backup()
    {
        using var key = NewKey();
        using var publicKey = PublicOnly(key);
        WriteBackup();
        await BackupSealing.SealAsync(publicKey, Files(), NotCalled, Ct);
        File.Delete(Bak + ".npqe");

        var opened = await BackupSealing.OpenAsync(key, Files(), NotCalled, Ct);

        opened.Problems.Should().ContainSingle().Which.Should().Be($"{Name}-Nabu.bak.npqe: missing");
        opened.Written.Should().BeEmpty();
        Files().Should().OnlyContain(f => !File.Exists(f.Path));
    }

    [Fact]
    public async Task A_copy_left_by_an_earlier_restore_is_replaced()
    {
        using var key = NewKey();
        using var publicKey = PublicOnly(key);
        var contents = WriteBackup();
        await BackupSealing.SealAsync(publicKey, Files(), NotCalled, Ct);
        await File.WriteAllTextAsync(Bak, "half of an old copy", Ct);

        var opened = await BackupSealing.OpenAsync(key, Files(), NotCalled, Ct);

        opened.Problems.Should().BeEmpty();
        (await File.ReadAllBytesAsync(Bak, Ct)).Should().Equal(contents[Bak]);
    }

    /// <summary>A backup folder with two stored files, and a database backup beside it larger than one chunk.</summary>
    private Dictionary<string, byte[]> WriteBackup()
    {
        var contents = new Dictionary<string, byte[]>
        {
            [Path.Combine(Folder, "files", "sha256", "ab.webp")] = RandomNumberGenerator.GetBytes(1000),
            [Path.Combine(Folder, "files", "exports", "guide.pdf")] = RandomNumberGenerator.GetBytes(0),
            [Bak] = RandomNumberGenerator.GetBytes(BackupSealing.ChunkSize + 4321),
        };
        foreach (var (path, bytes) in contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        return contents;
    }

    private string Bak => Path.Combine(_dir.Path, Name + "-Nabu.bak");

    private List<BackupSealedFile> Files() =>
    [
        new(Path.Combine(Folder, "files", "sha256", "ab.webp"), Name + "/files/sha256/ab.webp"),
        new(Path.Combine(Folder, "files", "exports", "guide.pdf"), Name + "/files/exports/guide.pdf"),
        new(Bak, Name + "-Nabu.bak"),
    ];

    /// <summary>The public key alone, as the server has it.</summary>
    private static MLKem PublicOnly(MLKem key) => MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, key.ExportEncapsulationKey());

    /// <summary>Every plaintext here is this process's own, so deleting it never needs SQL Server.</summary>
    private static Task NotCalled(string path, CancellationToken cancellationToken) =>
        throw new InvalidOperationException($"{path} should have been deleted directly.");
}
