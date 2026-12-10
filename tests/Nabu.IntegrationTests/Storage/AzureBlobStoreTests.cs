using System.Net;
using System.Text;
using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Storage;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Configuration;
using Testcontainers.Azurite;

namespace Nabu.IntegrationTests.Storage;

/// <summary>Azurite, Azure Storage's emulator (MIT), for the tests of the Azure Blob store.</summary>
public sealed class AzuriteFixture : IAsyncLifetime
{
    public AzuriteContainer Container { get; } = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:3.35.0")
        .WithInMemoryPersistence()
        .WithCommand("--skipApiVersionCheck")
        .Build();

    public string ConnectionString => Container.GetConnectionString();

    public async ValueTask InitializeAsync() => await Container.StartAsync();

    public async ValueTask DisposeAsync() => await Container.DisposeAsync();
}

/// <summary>
/// DEP-06 (ADR 0050): blobs in Azure Storage behave as on the local disk, the server runs on them (encrypted at rest
/// when switched on, SEC-10), and <c>storage migrate --from LocalDisk --to AzureBlob</c> copies a local store to Azure,
/// safely run twice; <c>--from</c> must name the store the server uses.
/// </summary>
public sealed class AzureBlobStoreTests(AzuriteFixture azurite, SqlServerFixture sql) : IClassFixture<AzuriteFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Blobs_are_written_read_listed_and_deleted_as_on_the_local_disk()
    {
        var store = new AzureBlobStore(Options.Create(new StorageOptions { Provider = "AzureBlob", AzureBlob = { ConnectionString = azurite.ConnectionString, ContainerName = "contract" } }));

        await PutAsync(store, "guides/a/one.webp", "first");
        await PutAsync(store, "guides/a/one.webp", "replaced");
        await PutAsync(store, "guides/b/two.webp", "second");
        await PutAsync(store, "exports/x.zip", "elsewhere");

        (await ReadAsync(store, "guides/a/one.webp")).Should().Be("replaced");
        (await store.ExistsAsync("guides/b/two.webp", Ct)).Should().BeTrue();
        (await store.OpenReadAsync("guides/missing.webp", Ct)).Should().BeNull("a missing blob reads as null");
        (await store.ListAsync("guides/", Ct).Select(b => b.Key).ToListAsync(Ct)).Should().BeEquivalentTo(["guides/a/one.webp", "guides/b/two.webp"]);

        await store.DeleteAsync("guides/a/one.webp", Ct);
        await store.DeleteAsync("guides/a/one.webp", Ct);
        (await store.ExistsAsync("guides/a/one.webp", Ct)).Should().BeFalse("deleting a missing blob is not an error");
        await FluentActions.Invoking(() => store.PutAsync("../escape", new MemoryStream(), Ct)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task The_server_keeps_its_files_in_Azure_sealed_with_its_key()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Storage:Provider"] = "AzureBlob";
        factory.Settings["Storage:AzureBlob:ConnectionString"] = azurite.ConnectionString;
        factory.Settings["Storage:AzureBlob:ContainerName"] = "server";
        factory.Settings["Storage:Encryption:Enabled"] = "true";
        factory.Settings["Storage:Encryption:Key"] = Convert.ToBase64String(new byte[32]);
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);

        var guide = await factory.CreateGuideAsync("owner@example.com", "Kept in Azure");
        (await owner.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = new BlobContainerClient(azurite.ConnectionString, "server").GetBlobClient(guide.ImageKey);
        var bytes = (await stored.DownloadContentAsync(Ct)).Value.Content.ToArray();
        Encoding.ASCII.GetString(bytes, 0, 4).Should().Be("NBE1", "Azure holds only sealed bytes");
        (await owner.OpenAsync($"/guides/{guide.Id}")).QuerySelector("img.step-image").Should().NotBeNull();
    }

    [Fact]
    public async Task Storage_migrate_copies_every_file_to_Azure_and_can_run_again()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Storage:AzureBlob:ConnectionString"] = azurite.ConnectionString;
        factory.Settings["Storage:AzureBlob:ContainerName"] = "migrated";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var guide = await factory.CreateGuideAsync("owner@example.com", "Moving house", uniqueImage: true);
        var disk = factory.Services.GetRequiredService<LocalDiskBlobStore>();
        await PutAsync(disk, "exports/old/report.zip", "an export");

        // --from must name the store the server uses; the brief's form names both.
        using var wrongSource = new StringWriter();
        (await StorageCommands.MigrateAsync(factory.Services, ["storage", "migrate", "--from", "AzureBlob", "--to", "LocalDisk"], wrongSource)).Should().Be(StorageCommands.Usage);
        wrongSource.ToString().Should().Contain("stores its files in LocalDisk").And.Contain("--from LocalDisk");
        (await StorageCommands.MigrateAsync(factory.Services, ["storage", "migrate", "--from", "S3", "--to", "AzureBlob"], TextWriter.Null)).Should().Be(StorageCommands.Usage);
        (await StorageCommands.MigrateAsync(factory.Services, ["storage", "migrate", "--from", "--to", "AzureBlob"], TextWriter.Null)).Should().Be(StorageCommands.Usage);
        (await new BlobContainerClient(azurite.ConnectionString, "migrated").ExistsAsync(Ct)).Value.Should().BeFalse("nothing was copied by the refused commands");

        using var output = new StringWriter();
        (await StorageCommands.MigrateAsync(factory.Services, ["storage", "migrate", "--from", "LocalDisk", "--to", "AzureBlob"], output)).Should().Be(StorageCommands.Done, output.ToString());
        output.ToString().Should().Contain("0 failed");

        var container = new BlobContainerClient(azurite.ConnectionString, "migrated");
        (await container.GetBlobClient(guide.ImageKey).DownloadContentAsync(Ct)).Value.Content.ToArray()
            .Should().Equal(await ReadBytesAsync(disk, guide.ImageKey), "the copy is byte for byte");
        (await container.GetBlobClient("exports/old/report.zip").ExistsAsync(Ct)).Value.Should().BeTrue();

        // A file already in the target is compared too: a stale or foreign copy is replaced from the source.
        await container.GetBlobClient("exports/old/report.zip").UploadAsync(BinaryData.FromString("tampered"), overwrite: true, Ct);
        using var again = new StringWriter();
        (await StorageCommands.MigrateAsync(factory.Services, ["storage", "migrate", "--to", "AzureBlob"], again)).Should().Be(StorageCommands.Done);
        again.ToString().Should().Contain("Copied 0 files", "everything was there already")
            .And.Contain("1 were there with different contents and were copied again").And.Contain("0 failed");
        (await container.GetBlobClient("exports/old/report.zip").DownloadContentAsync(Ct)).Value.Content.ToString().Should().Be("an export");

        using var third = new StringWriter();
        (await StorageCommands.MigrateAsync(factory.Services, ["storage", "migrate", "--to", "AzureBlob"], third)).Should().Be(StorageCommands.Done);
        third.ToString().Should().Contain("Copied 0 files").And.Contain("0 were there with different contents");
        (await StorageCommands.MigrateAsync(factory.Services, ["storage", "migrate", "--to", "LocalDisk"], TextWriter.Null)).Should().Be(StorageCommands.Usage, "the server already uses the local disk");
    }

    private static async Task PutAsync(IBlobStore store, string key, string text)
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await store.PutAsync(key, content, Ct);
    }

    private static async Task<string> ReadAsync(IBlobStore store, string key) => Encoding.UTF8.GetString(await ReadBytesAsync(store, key));

    private static async Task<byte[]> ReadBytesAsync(IBlobStore store, string key)
    {
        await using var stream = await store.OpenReadAsync(key, Ct);
        stream.Should().NotBeNull();
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }
}
