using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Storage;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Storage;

/// <summary>
/// SEC-10, NFR-09 (ADR 0087): with an ML-KEM key as well as the storage key, new blobs are NBE2, sealed so that both
/// keys are needed; NBE1 and plain blobs stay readable.
/// </summary>
public sealed class PostQuantumBlobStoreTests : IDisposable
{
    private static readonly byte[] Plaintext = "SEC-10 secret screenshot bytes"u8.ToArray();
    private readonly TempDirectory _dir = new();
    private readonly LocalDiskBlobStore _disk;
    private readonly byte[] _storageKey = RandomNumberGenerator.GetBytes(32);
    private readonly List<IDisposable> _disposables = [];

    public PostQuantumBlobStoreTests() =>
        _disk = new LocalDiskBlobStore(Options.Create(new StorageOptions { LocalDisk = { RootPath = _dir.Path } }));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _disposables.ForEach(d => d.Dispose());
        _dir.Dispose();
    }

    [Fact]
    public async Task New_blobs_are_NBE2_and_never_plaintext_on_disk()
    {
        var (store, _) = HybridStore();
        await store.PutAsync("images/s/a.webp", new MemoryStream(Plaintext), Ct);

        var onDisk = await File.ReadAllBytesAsync(BlobPath("images/s/a.webp"), Ct);
        onDisk.Take(8).Should().Equal("NBE2NPQE"u8.ToArray());
        onDisk.Should().HaveCount(4 + PostQuantumEnvelope.Overhead + Plaintext.Length, "about 1.1 KB more than the file");
        onDisk.AsSpan().IndexOf(Plaintext).Should().Be(-1);

        (await ReadAllAsync(store, "images/s/a.webp")).Should().Equal(Plaintext);
    }

    [Fact]
    public async Task NBE1_and_plain_blobs_stay_readable()
    {
        RequireMlKem();
        using var classic = new EncryptedBlobStore(_disk, _storageKey, NullLogger<EncryptedBlobStore>.Instance);
        await classic.PutAsync("images/s/old.webp", new MemoryStream(Plaintext), Ct);
        await _disk.PutAsync("images/s/plain.webp", new MemoryStream(Plaintext), Ct);
        (await File.ReadAllBytesAsync(BlobPath("images/s/old.webp"), Ct)).Take(4).Should().Equal("NBE1"u8.ToArray());

        var (store, _) = HybridStore();

        (await ReadAllAsync(store, "images/s/old.webp")).Should().Equal(Plaintext);
        (await ReadAllAsync(store, "images/s/plain.webp")).Should().Equal(Plaintext);
    }

    [Fact]
    public async Task Both_keys_are_needed()
    {
        var (store, mlKem) = HybridStore();
        await store.PutAsync("images/s/b.webp", new MemoryStream(Plaintext), Ct);

        using var otherStorageKey = new EncryptedBlobStore(_disk, RandomNumberGenerator.GetBytes(32), mlKem, NullLogger<EncryptedBlobStore>.Instance);
        var (otherMlKemStore, _) = HybridStore();
        using var withoutMlKem = new EncryptedBlobStore(_disk, _storageKey, NullLogger<EncryptedBlobStore>.Instance);

        await ((Func<Task>)(() => ReadAllAsync(otherStorageKey, "images/s/b.webp"))).Should().ThrowAsync<CryptographicException>()
            .WithMessage("*failed integrity verification*");
        await ((Func<Task>)(() => ReadAllAsync(otherMlKemStore, "images/s/b.webp"))).Should().ThrowAsync<CryptographicException>()
            .WithMessage("*failed integrity verification*");
        await ((Func<Task>)(() => ReadAllAsync(withoutMlKem, "images/s/b.webp"))).Should().ThrowAsync<CryptographicException>()
            .WithMessage("*sealed with an ML-KEM key*Storage:Encryption:MlKemPrivateKeyPath*");
    }

    [Fact]
    public async Task Any_changed_byte_is_detected()
    {
        var (store, _) = HybridStore();
        await store.PutAsync("images/s/c.webp", new MemoryStream(Plaintext), Ct);
        var path = BlobPath("images/s/c.webp");
        var original = await File.ReadAllBytesAsync(path, Ct);

        // The magic itself is left out: a blob without one is read as written before encryption, as with NBE1.
        for (var i = 4; i < original.Length; i++)
        {
            var tampered = original.ToArray();
            tampered[i] ^= 0x01;
            await File.WriteAllBytesAsync(path, tampered, Ct);
            var read = () => ReadAllAsync(store, "images/s/c.webp");
            await read.Should().ThrowAsync<CryptographicException>($"byte {i} was changed");
        }
    }

    [Fact]
    public async Task A_blob_cannot_be_moved_to_another_key()
    {
        var (store, _) = HybridStore();
        await store.PutAsync("images/s/d.webp", new MemoryStream(Plaintext), Ct);
        File.Copy(BlobPath("images/s/d.webp"), BlobPath("images/s/e.webp"));

        var read = () => ReadAllAsync(store, "images/s/e.webp");
        await read.Should().ThrowAsync<CryptographicException>();
    }

    private (EncryptedBlobStore Store, MLKem MlKem) HybridStore()
    {
        var mlKem = NewKey();
        var store = new EncryptedBlobStore(_disk, _storageKey, mlKem, NullLogger<EncryptedBlobStore>.Instance);
        _disposables.Add(store);
        _disposables.Add(mlKem);
        return (store, mlKem);
    }

    private string BlobPath(string key) => Path.Combine([_dir.Path, .. key.Split('/')]);

    private static async Task<byte[]> ReadAllAsync(EncryptedBlobStore store, string key)
    {
        await using var stream = await store.OpenReadAsync(key, Ct);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }
}
