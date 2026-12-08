using System.Net;
using Azure.Storage.Blobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Media;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Recordings;
using Nabu.Web.Configuration;

namespace Nabu.IntegrationTests.Storage;

/// <summary>
/// DEP-06 (ADR 0050), v0.5 acceptance: with Azure Blob storage every feature that keeps files works as on the local
/// disk. A recording becomes a guide with its screenshots in Azure; readers get renditions and the image flattened with
/// its layers; exports are written and downloaded; a workspace file carries the screenshots out and back in; a backup
/// holds the files and a restore puts a lost one back; and deleting the guide for good removes its files from Azure
/// once nothing shows them.
/// </summary>
public sealed class AzureFeatureTests(AzuriteFixture azurite, SqlServerFixture sql) : IClassFixture<AzuriteFixture>, IAsyncLifetime
{
    private const string Container = "features";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nabu-azure-features-" + Guid.NewGuid().ToString("N"));
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _factory.Settings["Storage:Provider"] = "AzureBlob";
        _factory.Settings["Storage:AzureBlob:ConnectionString"] = azurite.ConnectionString;
        _factory.Settings["Storage:AzureBlob:ContainerName"] = Container;
        _factory.Settings["ConnectionStrings:Admin"] = _factory.ConnectionString;
        _factory.Settings["Backup:Path"] = Path.Combine(_folder, "backups");
        _factory.Settings["Backup:SqlServerPath"] = "/var/opt/mssql/data";
        _factory.AllowExtension();
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _factory.DisposeAsync();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task Every_feature_that_keeps_files_works_on_Azure()
    {
        var azure = new BlobContainerClient(azurite.ConnectionString, Container);
        using var api = _factory.BearerClient(await _factory.AccessTokenAsync(_owner));

        // A recording (CAP-08) becomes a guide; its screenshots are stored in Azure.
        var recording = await Recorder.RecordGuideAsync(_factory, api, Recorder.Navigate(1), Recorder.Click(2, "New expense", "#new"));
        recording.GuideId.Should().NotBeNull(recording.FailureReason);
        var guideId = recording.GuideId!.Value;
        var steps = await GuideData.QueryAsync(_factory, db => db.Steps.Where(s => s.GuideId == guideId && s.ImageBlobKey != null).ToListAsync(Ct));
        steps.Should().NotBeEmpty();
        foreach (var step in steps)
        {
            (await azure.GetBlobClient(step.ImageBlobKey).ExistsAsync(Ct)).Value.Should().BeTrue("screenshots are kept in Azure");
        }

        // Readers get renditions (made from Azure and kept there) and the image flattened with its layers.
        var viewer = await _owner.OpenAsync($"/guides/{guideId}");
        var image = viewer.QuerySelector("img.step-image")!.GetAttribute("src")!;
        var picture = await _owner.GetAsync(image);
        if (TestBrowser.IsRedirect(picture.StatusCode))
        {
            // ADR 0011: the step's address sends the browser on to the signed address of the rendition.
            picture = await _owner.GetAsync(TestBrowser.Location(picture));
        }

        picture.StatusCode.Should().Be(HttpStatusCode.OK);
        var ownerId = await _factory.UserIdAsync("owner@example.com");
        (await _owner.GetAsync(await _factory.FlattenedUrlAsync(steps[0].Id, MediaAudience.ForUser(ownerId)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // Exports are written to Azure and downloaded from it.
        var (pdf, _, pdfBytes) = await Exports.ExportAsync(_factory, api, () => api.RequestExportAsync(guideId, "Pdf"));
        pdfBytes.Take(4).Should().Equal("%PDF"u8.ToArray(), pdf.FailureReason);
        var (_, _, markdown) = await Exports.ExportAsync(_factory, api, () => api.RequestExportAsync(guideId, "Markdown"));
        markdown.Should().NotBeEmpty();

        // A workspace file carries the screenshots out of Azure and back into it (EXP-08).
        var file = Path.Combine(_folder, "acme.nabu-workspace.zip");
        (await WorkspaceCommands.ExportAsync(_factory.Services, ["workspace", "export", "acme", file], TextWriter.Null)).Should().Be(WorkspaceCommands.Done);
        using (var imported = new StringWriter())
        {
            (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", file, "--owner", "owner@example.com", "--name", "Acme copy"], imported)).Should().Be(WorkspaceCommands.Done, imported.ToString());
            imported.ToString().Should().NotContain("Note:");
        }

        // A backup holds the files in Azure; a restore puts back one that was lost (DEP-09).
        using (var backup = new StringWriter())
        {
            (await BackupCommands.BackupAsync(_factory.Services, backup)).Should().Be(BackupCommands.Done, backup.ToString());
        }

        var name = Directory.GetDirectories(Path.Combine(_folder, "backups")).Select(Path.GetFileName).Single()!;
        await azure.GetBlobClient(steps[0].ImageBlobKey).DeleteAsync(cancellationToken: Ct);
        using (var restore = new StringWriter())
        {
            (await BackupCommands.RestoreAsync(_factory.Services, ["restore", name, "--yes"], restore)).Should().Be(BackupCommands.Done, restore.ToString());
        }

        SqlConnection.ClearAllPools();
        (await azure.GetBlobClient(steps[0].ImageBlobKey).ExistsAsync(Ct)).Value.Should().BeTrue("the restore put the file back in Azure");

        // Deleted for good, the guide's own files leave Azure once nothing shows them (LIB-08, ADR 0027). The copy in the
        // imported workspace shows the same screenshots, so it goes to the trash too.
        foreach (var guide in await GuideData.QueryAsync(_factory, db => db.Guides.Select(g => g.Id).ToListAsync(Ct)))
        {
            var entry = await _factory.TrashGuideAsync(guide, ownerId);
            await _factory.BackdateAsync(entry, DateTime.UtcNow.AddYears(-1));
        }

        (await _factory.PurgeTrashAsync()).Should().BePositive();
        await _factory.SweepImagesAsync(DateTime.UtcNow);
        await _factory.SweepImagesAsync(DateTime.UtcNow.AddDays(30));
        foreach (var step in steps)
        {
            (await azure.GetBlobClient(step.ImageBlobKey).ExistsAsync(Ct)).Value.Should().BeFalse("nothing shows it any more");
        }
    }
}
