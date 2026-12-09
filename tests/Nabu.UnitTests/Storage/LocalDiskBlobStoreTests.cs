using System.Text;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Storage;

namespace Nabu.UnitTests.Storage;

public sealed class LocalDiskBlobStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly LocalDiskBlobStore _store;

    public LocalDiskBlobStoreTests() =>
        _store = new LocalDiskBlobStore(Options.Create(new StorageOptions { LocalDisk = { RootPath = _dir.Path } }));

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Round_trips_content()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.PutAsync("images/a/b.bin", new MemoryStream("hello"u8.ToArray()), ct);

        (await _store.ExistsAsync("images/a/b.bin", ct)).Should().BeTrue();
        await using var read = await _store.OpenReadAsync("images/a/b.bin", ct);
        using var reader = new StreamReader(read!, Encoding.UTF8);
        (await reader.ReadToEndAsync(ct)).Should().Be("hello");
    }

    [Fact]
    public async Task Missing_blob_returns_null_and_delete_is_idempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        (await _store.OpenReadAsync("images/none/x.bin", ct)).Should().BeNull();
        await _store.DeleteAsync("images/none/x.bin", ct);
    }

    [Fact]
    public async Task Overwrites_existing_blob()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.PutAsync("x/y.bin", new MemoryStream([1, 2, 3]), ct);
        await _store.PutAsync("x/y.bin", new MemoryStream([9]), ct);
        await using var read = await _store.OpenReadAsync("x/y.bin", ct);
        using var copy = new MemoryStream();
        await read!.CopyToAsync(copy, ct);
        copy.ToArray().Should().Equal(9);
    }

    [Fact]
    public async Task Refuses_path_traversal()
    {
        var act = () => _store.PutAsync("../outside.bin", new MemoryStream([1]), TestContext.Current.CancellationToken);
        await act.Should().ThrowAsync<ArgumentException>();
        File.Exists(Path.Combine(Path.GetDirectoryName(_dir.Path)!, "outside.bin")).Should().BeFalse();
    }
}
