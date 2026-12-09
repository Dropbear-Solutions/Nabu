using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Storage;

namespace Nabu.UnitTests.Storage;

/// <summary>SEC-10: blobs are encrypted at rest when Storage:Encryption is enabled.</summary>
public sealed class EncryptedBlobStoreTests : IDisposable
{
    private static readonly byte[] Plaintext = "SEC-10 secret screenshot bytes"u8.ToArray();
    private readonly TempDirectory _dir = new();
    private readonly LocalDiskBlobStore _disk;
    private readonly EncryptedBlobStore _store;

    public EncryptedBlobStoreTests()
    {
        _disk = new LocalDiskBlobStore(Options.Create(new StorageOptions { LocalDisk = { RootPath = _dir.Path } }));
        _store = new EncryptedBlobStore(_disk, RandomNumberGenerator.GetBytes(32), NullLogger<EncryptedBlobStore>.Instance);
    }

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Round_trips_and_never_writes_plaintext_to_disk()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.PutAsync("images/s/a.webp", new MemoryStream(Plaintext), ct);

        var onDisk = await File.ReadAllBytesAsync(Path.Combine(_dir.Path, "images", "s", "a.webp"), ct);
        onDisk.AsSpan().IndexOf(Plaintext).Should().Be(-1, "the file on disk must not contain the plaintext");
        onDisk.Take(4).Should().Equal("NBE1"u8.ToArray());

        (await ReadAllAsync(_store, "images/s/a.webp")).Should().Equal(Plaintext);
    }

    [Fact]
    public async Task Detects_tampering()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.PutAsync("images/s/b.webp", new MemoryStream(Plaintext), ct);
        var path = Path.Combine(_dir.Path, "images", "s", "b.webp");
        var bytes = await File.ReadAllBytesAsync(path, ct);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes, ct);

        var act = () => ReadAllAsync(_store, "images/s/b.webp");
        await act.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task Ciphertext_cannot_be_moved_to_another_key()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.PutAsync("images/s/c.webp", new MemoryStream(Plaintext), ct);
        File.Copy(Path.Combine(_dir.Path, "images", "s", "c.webp"), Path.Combine(_dir.Path, "images", "s", "d.webp"));

        var act = () => ReadAllAsync(_store, "images/s/d.webp");
        await act.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task Wrong_key_cannot_decrypt()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.PutAsync("images/s/e.webp", new MemoryStream(Plaintext), ct);
        using var other = new EncryptedBlobStore(_disk, RandomNumberGenerator.GetBytes(32), NullLogger<EncryptedBlobStore>.Instance);

        var act = () => ReadAllAsync(other, "images/s/e.webp");
        await act.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task Reads_blobs_written_before_encryption_was_enabled()
    {
        var ct = TestContext.Current.CancellationToken;
        await _disk.PutAsync("images/s/legacy.webp", new MemoryStream(Plaintext), ct);
        (await ReadAllAsync(_store, "images/s/legacy.webp")).Should().Equal(Plaintext);
    }

    private static async Task<byte[]> ReadAllAsync(EncryptedBlobStore store, string key)
    {
        await using var stream = await store.OpenReadAsync(key, TestContext.Current.CancellationToken);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, TestContext.Current.CancellationToken);
        return copy.ToArray();
    }
}
