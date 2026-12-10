using System.IO.Compression;
using System.Net;
using System.Text;
using Azure.Storage.Blobs;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Media;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;
using Nabu.IntegrationTests.Recordings;
using Nabu.Web.Configuration;

namespace Nabu.IntegrationTests.Storage;

/// <summary>
/// DEP-06 (ADR 0050), v0.5 acceptance: with Azure Blob storage every feature that keeps files works as on the local
/// disk. A recording becomes a guide with its screenshots in Azure; readers get renditions and the image flattened with
/// its layers; exports are written and downloaded; a workspace file carries the screenshots out and back in; a backup
/// holds the files and a restore puts a lost one back; and deleting the guide for good removes its files from Azure
/// once nothing shows them. v0.5 acceptance criterion 12 for the v1.0 features too: a page's images, videos and files,
/// the workspace's logo, the personal-data zip, and the Word and HTML exports.
/// </summary>
public sealed class AzureFeatureTests(AzuriteFixture azurite, SqlServerFixture sql) : IClassFixture<AzuriteFixture>, IAsyncLifetime
{
    private const string Container = "features";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nabu-azure-features-" + Guid.NewGuid().ToString("N"));
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A page's file: its address checks access and redirects to a signed /media URL (ADR 0080), followed here.</summary>
    private async Task<HttpResponseMessage> FollowAsync(string url)
    {
        var redirect = await _owner.GetAsync(url);
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect, url);
        return await _owner.GetAsync(TestBrowser.Location(redirect));
    }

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

    [Fact]
    public async Task Pages_the_logo_the_personal_data_zip_and_word_and_html_exports_keep_their_files_on_Azure()
    {
        var azure = new BlobContainerClient(azurite.ConnectionString, Container);
        using var api = _factory.BearerClient(await _factory.AccessTokenAsync(_owner));

        // PAG-02: a page's image, uploaded video and file are stored in Azure, and served from it, with the image's
        // renditions (GEN-07).
        var pageId = (await _owner.CreatePageAsync("Expenses handbook")).Id();
        var image = await _owner.UploadedAsync(pageId, await _owner.AddBlockAsync(pageId, "Image", new { text = "The expenses form" }), TestImages.Png(1280, 720), "form.png", "image/png");
        var video = await _owner.UploadedAsync(pageId, await _owner.AddBlockAsync(pageId, "Video"), PageApi.Mp4, "intro.mp4", "video/mp4");
        var file = await _owner.UploadedAsync(pageId, await _owner.AddBlockAsync(pageId, "File", new { text = "The policy" }), "Claim within 30 days."u8.ToArray(), "policy.txt", "text/plain");
        var pageFiles = await GuideData.QueryAsync(_factory, db => db.PageBlocks.Where(b => b.PageId == pageId && b.FileKey != null).Select(b => b.FileKey!).ToListAsync(Ct));
        pageFiles.Should().HaveCount(3);
        foreach (var key in pageFiles)
        {
            (await azure.GetBlobClient(key).ExistsAsync(Ct)).Value.Should().BeTrue("a page's files are kept in Azure");
        }

        // A page's files are served from signed /media URLs (ADR 0080), read from Azure.
        var imageUrl = image.GetProperty("fileUrl").GetString()!;
        var picture = await FollowAsync(imageUrl);
        picture.StatusCode.Should().Be(HttpStatusCode.OK);
        picture.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        (await FollowAsync(imageUrl + "&w=400")).StatusCode.Should().Be(HttpStatusCode.OK, "a rendition 400 pixels wide is made");
        var renditions = await GuideData.QueryAsync(_factory, db => db.ImageRenditions.Select(r => r.BlobKey).ToListAsync(Ct));
        renditions.Should().NotBeEmpty();
        foreach (var key in renditions)
        {
            (await azure.GetBlobClient(key).ExistsAsync(Ct)).Value.Should().BeTrue("renditions are kept in Azure");
        }

        (await (await FollowAsync(video.GetProperty("fileUrl").GetString()!)).Content.ReadAsByteArrayAsync(Ct)).Should().Equal(PageApi.Mp4);
        (await (await FollowAsync(file.GetProperty("fileUrl").GetString()!)).Content.ReadAsStringAsync(Ct)).Should().Be("Claim within 30 days.");

        // BRD-01, BRD-02: the workspace's logo is kept in Azure, and heads the Word and HTML exports, which are written to
        // Azure with the screenshots and the page's image read from it (EXP-03, EXP-06, ADR 0074).
        await _owner.OpenAsync("/w/acme/settings");
        await _owner.SubmitAsync("form[action*='handler=Logo']", file: ("logo", "logo.png", TestImages.Png(300, 100), "image/png"));
        var logo = await GuideData.QueryAsync(_factory, db => db.Workspaces.Where(w => w.Name == "Acme").Select(w => w.LogoBlobKey).SingleAsync(Ct));
        logo.Should().NotBeNull();
        (await azure.GetBlobClient(logo!).ExistsAsync(Ct)).Value.Should().BeTrue("the logo is kept in Azure");
        var guide = await _factory.CreateGuideAsync("owner@example.com", "Claiming expenses", uniqueImage: true);

        var (word, _, docx) = await Exports.ExportAsync(_factory, api, () => api.RequestExportAsync(guide.Id, "Word"));
        using (var document = WordprocessingDocument.Open(new MemoryStream(docx), isEditable: false))
        {
            document.MainDocumentPart!.Document!.Body!.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>().Select(d => d.Description!.Value)
                .Should().HaveCount(2, "the logo and the screenshot, both read from Azure").And.Contain("Acme");
        }

        var (html, _, single) = await Exports.ExportAsync(_factory, api, () => api.RequestExportAsync(guide.Id, "Html"));
        Encoding.UTF8.GetString(single).Should().Contain("<img class=\"logo\" src=\"data:image/png;base64,").And.Contain("Claiming expenses");
        var (pageExport, _, pageDocx) = await Exports.ExportAsync(_factory, _owner.Client, () => _owner.RequestPageExportAsync(pageId, "Word"));
        using (var document = WordprocessingDocument.Open(new MemoryStream(pageDocx), isEditable: false))
        {
            document.MainDocumentPart!.ImageParts.Should().HaveCountGreaterThanOrEqualTo(2, "the logo and the page's image, both read from Azure");
        }

        foreach (var id in new[] { word.Id, html.Id, pageExport.Id })
        {
            var key = await GuideData.QueryAsync(_factory, db => db.ExportFiles.Where(e => e.Id == id).Select(e => e.BlobKey!).SingleAsync(Ct));
            (await azure.GetBlobClient(key).ExistsAsync(Ct)).Value.Should().BeTrue("exports are written to Azure");
        }

        // ADM-09 (ADR 0075): the personal-data zip carries the person's picture out of Azure.
        await _owner.OpenAsync("/Account/Profile");
        (await _owner.SubmitAsync("form[action*='handler=Avatar']", file: ("avatar", "me.png", TestImages.Png(300, 300), "image/png"))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var ownerId = await _factory.UserIdAsync("owner@example.com");
        var avatar = await GuideData.QueryAsync(_factory, db => db.Users.Where(u => u.Id == ownerId).Select(u => u.AvatarBlobKey).SingleAsync(Ct));
        avatar.Should().NotBeNull();
        var stored = (await azure.GetBlobClient(avatar!).DownloadContentAsync(Ct)).Value.Content.ToArray();
        var download = await _owner.GetAsync("/Account/Profile?handler=DownloadData");
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        using var zip = new ZipArchive(new MemoryStream(await download.Content.ReadAsByteArrayAsync(Ct)));
        zip.GetEntry(PersonalDataService.DataFileName).Should().NotBeNull();
        var entry = zip.Entries.Should().ContainSingle(e => e.FullName.StartsWith("avatar", StringComparison.Ordinal)).Subject;
        await using var content = await entry.OpenAsync(Ct);
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, Ct);
        copy.ToArray().Should().Equal(stored, "the zip holds the picture as Azure keeps it");
    }
}
