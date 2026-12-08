using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Storage;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using SkiaSharp;

namespace Nabu.IntegrationTests.Storage;

/// <summary>
/// ADR 0027 and 0028: step images are stored once by content and shared; a file is deleted only once nothing has
/// shown it for a day, never while it is being stored again; a signed URL serves an image only for the guide it
/// names; renditions come in every size for <c>srcset</c> (GEN-07, NFR-04).
/// </summary>
public sealed class ContentAddressedImageTests(GuideFixture app, SqlServerFixture sql) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Identical_images_are_stored_once_under_their_hash_and_registered()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Same picture twice");
        var png = TestImages.UniquePng(640, 360);

        var first = await SetImageAsync(guide.ImageStepId, png);
        var second = await SetImageAsync(guide.TextStepId, png);

        second.Should().Be(first).And.MatchRegex("^sha256/[0-9a-f]{64}\\.webp$");
        var stored = await ReadAsync(first);
        first.Should().Be(BlobKeys.ForContent(stored, "webp"), "the key is the hash of the stored bytes");
        var registration = await GuideData.QueryAsync(app.Factory, db => db.Blobs.AsNoTracking().SingleAsync(b => b.Key == first, Ct));
        registration.Length.Should().Be(stored.Length);
        registration.OrphanedUtc.Should().BeNull();
    }

    [Fact]
    public async Task The_database_computes_the_same_image_source_hash_as_the_server()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Source hash");

        var step = await StepAsync(guide.ImageStepId);
        step.ImageSourceHash.Should().Equal(ImageSource.Hash(step.ImageBlobKey!, step.ViewJson));

        await GuideData.ExecuteAsync(app.Factory, db => db.Steps.Where(s => s.Id == guide.ImageStepId).ExecuteUpdateAsync(set => set.SetProperty(s => s.ViewJson, (string?)null), Ct));
        step = await StepAsync(guide.ImageStepId);
        step.ImageSourceHash.Should().Equal(ImageSource.Hash(step.ImageBlobKey!, null));

        (await StepAsync(guide.TextStepId)).ImageSourceHash.Should().BeNull("a step without an image shows nothing");
    }

    [Fact]
    public async Task An_unused_image_is_deleted_a_day_after_the_sweep_first_finds_it_unless_it_is_stored_again()
    {
        var data = await WebpAsync(TestImages.UniquePng());
        var key = await StoreAsync(data);
        var now = DateTime.UtcNow;

        await app.Factory.SweepImagesAsync(now);
        (await OrphanedAsync(key)).Should().Be(now, "nothing shows it");

        // Stored again (a new upload of the same picture) before the day is over: it stays.
        (await StoreAsync(data)).Should().Be(key);
        (await OrphanedAsync(key)).Should().BeNull();
        await app.Factory.SweepImagesAsync(now.AddDays(2));
        (await ExistsAsync(key)).Should().BeTrue();

        // Still unused a day after the sweep marked it again: the file and its registration go.
        await app.Factory.SweepImagesAsync(now.AddDays(4));
        (await ExistsAsync(key)).Should().BeFalse();
        (await GuideData.QueryAsync(app.Factory, db => db.Blobs.AnyAsync(b => b.Key == key, Ct))).Should().BeFalse();

        // Storing it once more writes the file again.
        (await StoreAsync(data)).Should().Be(key);
        (await ReadAsync(key)).Should().Equal(data);
    }

    [Fact]
    public async Task Storing_an_image_waits_for_a_deletion_in_progress_and_then_writes_the_file_again()
    {
        var data = await WebpAsync(TestImages.UniquePng());
        var key = await StoreAsync(data);

        // The clean-up holds the registration while it deletes the file (as StorageCleanupTask does)...
        await using var connection = new SqlConnection(app.Factory.AppConnectionStrings.App);
        await connection.OpenAsync(Ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        await RunAsync(connection, transaction, "SELECT [OrphanedUtc] FROM [Blobs] WITH (UPDLOCK, HOLDLOCK) WHERE [Key] = @key", key);

        // ...so storing the same picture now waits...
        var store = StoreAsync(data);
        await Task.Delay(TimeSpan.FromMilliseconds(750), Ct);
        store.IsCompleted.Should().BeFalse("the registration is locked by the clean-up");

        await app.Factory.Services.GetRequiredService<IBlobStore>().DeleteAsync(key, Ct);
        await RunAsync(connection, transaction, "DELETE FROM [Blobs] WHERE [Key] = @key", key);
        await transaction.CommitAsync(Ct);

        // ...and then registers it again and writes the file the clean-up just deleted.
        (await store).Should().Be(key);
        (await ReadAsync(key)).Should().Equal(data);
        (await GuideData.QueryAsync(app.Factory, db => db.Blobs.AnyAsync(b => b.Key == key && b.OrphanedUtc == null, Ct))).Should().BeTrue();
    }

    [Fact]
    public async Task A_signed_url_serves_an_image_only_for_the_guide_it_names()
    {
        // Ed's guide (Acme) and Mallory's (Globex) show the same picture, so they share one stored file.
        var ours = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Ours");
        var theirs = await app.Factory.CreateGuideAsync(GuideFixture.Mallory, "Theirs");
        theirs.ImageKey.Should().Be(ours.ImageKey);
        var mallory = app.Browser(GuideFixture.Mallory);
        var malloryId = await app.Factory.UserIdAsync(GuideFixture.Mallory);
        var edId = await app.Factory.UserIdAsync(GuideFixture.Ed);

        // The original, for the guide that shows it to her: served.
        (await mallory.GetAsync(app.Factory.Sign(theirs.ImageKey, MediaAudience.ForUser(malloryId), theirs.Id))).StatusCode.Should().Be(HttpStatusCode.OK);

        // The same file named for Ed's guide: refused, whether signed that way or edited to say so.
        (await mallory.GetAsync(app.Factory.Sign(ours.ImageKey, MediaAudience.ForUser(malloryId), ours.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var swapped = app.Factory.Sign(theirs.ImageKey, MediaAudience.ForUser(malloryId), theirs.Id).Replace(theirs.Id.ToString("N"), ours.Id.ToString("N"), StringComparison.Ordinal);
        (await mallory.GetAsync(swapped)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Browser(GuideFixture.Ed).GetAsync(app.Factory.Sign(theirs.ImageKey, MediaAudience.ForUser(edId), theirs.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound, "Ed is not in Globex");

        // Renditions are shared too, and checked the same way.
        var rendition = await app.Factory.FlattenedUrlAsync(theirs.ImageStepId, MediaAudience.ForUser(malloryId));
        (await mallory.GetAsync(rendition)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await mallory.GetAsync(rendition.Replace(theirs.Id.ToString("N"), ours.Id.ToString("N"), StringComparison.Ordinal))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var renditionKey = new Uri("https://nabu.test" + rendition).AbsolutePath[MediaUrlSigner.RoutePrefix.Length..];
        (await mallory.GetAsync(app.Factory.Sign(renditionKey, MediaAudience.ForUser(malloryId), ours.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await mallory.GetAsync(app.Factory.Sign(renditionKey, null, theirs.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound, "guide content always needs an audience and a guide");
    }

    [Fact]
    public async Task The_viewer_and_library_offer_every_size_and_each_address_serves_that_size()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Large screenshot");
        await SetImageAsync(guide.ImageStepId, TestImages.UniquePng(1600, 900));
        var ed = app.Browser(GuideFixture.Ed);

        var page = await ed.OpenAsync($"/guides/{guide.Id}");
        var image = page.QuerySelector("img.step-image")!;
        var path = $"/guides/{guide.Id}/steps/{guide.ImageStepId}/image";
        image.GetAttribute("srcset").Should().Be($"{path}?w=400 400w, {path}?w=800 800w, {path}?w=1280 1280w, {path} 1600w");
        image.GetAttribute("sizes").Should().Be("(min-width: 62rem) 60rem, 100vw");
        image.GetAttribute("src").Should().Be(path);
        image.GetAttribute("loading").Should().Be("lazy");

        foreach (var (size, width) in new[] { (400, 400), (800, 800), (1280, 1280), (1920, 1600) })
        {
            var redirect = await ed.GetAsync($"{path}?w={size}");
            redirect.StatusCode.Should().Be(HttpStatusCode.Redirect);
            var bytes = await (await ed.GetAsync(TestBrowser.Location(redirect))).Content.ReadAsByteArrayAsync(Ct);
            using var decoded = SKBitmap.Decode(bytes);
            decoded.Width.Should().Be(width, $"?w={size} asks for at most {size} pixels");
        }

        var library = await ed.OpenAsync("/");
        var thumbnail = library.QuerySelector($"article[data-guide-id='{guide.Id}'] img.guide-thumb")!;
        thumbnail.GetAttribute("srcset").Should().Be($"/guides/{guide.Id}/thumbnail 400w, /guides/{guide.Id}/thumbnail?w=800 800w");
        using (var small = SKBitmap.Decode(await (await ed.GetAsync(TestBrowser.Location(await ed.GetAsync($"/guides/{guide.Id}/thumbnail")))).Content.ReadAsByteArrayAsync(Ct)))
        {
            small.Width.Should().Be(400);
        }
    }

    [Fact]
    public async Task Renditions_no_step_shows_and_those_of_an_older_renderer_are_swept()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Changing layers", uniqueImage: true);
        var ed = MediaAudience.ForUser(await app.Factory.UserIdAsync(GuideFixture.Ed));
        await app.Factory.FlattenedUrlAsync(guide.ImageStepId, ed);
        var before = await app.Factory.RenditionsAsync(guide.ImageStepId);
        before.Should().NotBeEmpty();

        // New layers: the old renditions show a picture no step shows any more.
        await app.Factory.SetViewAsync(guide.ImageStepId, StepView.Default);
        await app.Factory.FlattenedUrlAsync(guide.ImageStepId, ed);
        var current = await app.Factory.RenditionsAsync(guide.ImageStepId);

        // And one made by an older renderer for the current picture.
        var stale = $"renditions/{Guid.NewGuid():N}.webp";
        await app.Factory.Services.GetRequiredService<IBlobStore>().PutAsync(stale, new MemoryStream([1, 2, 3]), Ct);
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            var step = await db.Steps.AsNoTracking().SingleAsync(s => s.Id == guide.ImageStepId, Ct);
            db.ImageRenditions.Add(new ImageRendition { SourceHash = step.ImageSourceHash!, RendererVersion = current[0].RendererVersion - 1, Size = 0, BlobKey = stale, Width = 1, Height = 1, CreatedUtc = DateTime.UtcNow });
        });

        await app.Factory.SweepImagesAsync(DateTime.UtcNow);
        (await ExistsAsync(before[0].BlobKey)).Should().BeTrue("kept for a day");
        await app.Factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));

        foreach (var key in before.Select(r => r.BlobKey).Append(stale))
        {
            (await ExistsAsync(key)).Should().BeFalse(key);
            (await GuideData.QueryAsync(app.Factory, db => db.ImageRenditions.AnyAsync(r => r.BlobKey == key, Ct))).Should().BeFalse();
        }

        foreach (var key in current.Select(r => r.BlobKey))
        {
            (await ExistsAsync(key)).Should().BeTrue("the step shows it");
        }
    }

    [Fact]
    public async Task Images_saved_before_v05_move_to_their_content_address_in_the_background()
    {
        // A server of its own: the re-key job looks at every step in the database.
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await factory.CreateOwnerOfNewWorkspaceAsync("owner@example.com", "Acme");
        var moved = await factory.CreateGuideAsync("owner@example.com", "Moved", uniqueImage: true);
        var missing = await factory.CreateGuideAsync("owner@example.com", "Lost its file", uniqueImage: true);
        var blobs = factory.Services.GetRequiredService<IBlobStore>();

        // As v0.1 stored them: a random key under the guide's folder, and no registration.
        var original = await ReadAsync(factory, moved.ImageKey);
        var legacy = $"guides/{moved.Id:N}/{Guid.NewGuid():N}.webp";
        var lost = $"guides/{missing.Id:N}/{Guid.NewGuid():N}.webp";
        await blobs.PutAsync(legacy, new MemoryStream(original), Ct);
        foreach (var guide in new[] { moved, missing })
        {
            await blobs.DeleteAsync(guide.ImageKey, Ct);
        }

        await GuideData.ExecuteAsync(factory, async db =>
        {
            await db.Steps.Where(s => s.Id == moved.ImageStepId).ExecuteUpdateAsync(set => set.SetProperty(s => s.ImageBlobKey, legacy), Ct);
            await db.Steps.Where(s => s.Id == missing.ImageStepId).ExecuteUpdateAsync(set => set.SetProperty(s => s.ImageBlobKey, lost), Ct);
            await db.Blobs.ExecuteDeleteAsync(Ct);
        });

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<StepImageRekeyScheduler>().RunAsync(Ct);
        }

        await factory.RunJobsAsync();

        var step = await GuideData.QueryAsync(factory, db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == moved.ImageStepId, Ct));
        step.ImageBlobKey.Should().Be(moved.ImageKey, "the same picture has the same address");
        (await ReadAsync(factory, step.ImageBlobKey!)).Should().Equal(original);
        (await GuideData.QueryAsync(factory, db => db.Blobs.AnyAsync(b => b.Key == step.ImageBlobKey, Ct))).Should().BeTrue();
        (await factory.RenditionsAsync(moved.ImageStepId)).Should().NotBeEmpty("the guide's renditions were rebuilt for the new key");
        (await GuideData.QueryAsync(factory, db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == missing.ImageStepId, Ct))).ImageBlobKey.Should().Be(lost, "a missing file cannot move");
        factory.Logs.AllText.Should().Contain($"The image of step {missing.ImageStepId} ({lost}) is missing from the blob store");

        // The old file stays until the daily sweep finds nothing refers to it.
        (await blobs.ExistsAsync(legacy, Ct)).Should().BeTrue();
        File.SetLastWriteTimeUtc(Path.Combine(factory.BlobRoot, legacy), DateTime.UtcNow.AddDays(-2));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<Nabu.Core.Jobs.IMaintenanceTask>().OfType<StorageCleanupTask>().Single().SweepFilesAsync(DateTime.UtcNow, Ct);
        }

        (await blobs.ExistsAsync(legacy, Ct)).Should().BeFalse();
        (await blobs.ExistsAsync(step.ImageBlobKey!, Ct)).Should().BeTrue();
    }

    private static async Task RunAsync(SqlConnection connection, SqlTransaction transaction, string sql, string key)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@key", System.Data.SqlDbType.NVarChar, BlobKeys.MaxLength).Value = key;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private Task<Step> StepAsync(Guid stepId) =>
        GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == stepId, Ct));

    /// <summary>Gives a step a new picture, as an upload would: re-encoded, stored by content, layers reset.</summary>
    private async Task<string> SetImageAsync(Guid stepId, byte[] png)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var image = await scope.ServiceProvider.GetRequiredService<IImageProcessor>().ProcessAsync(new MemoryStream(png), new ImageProcessingOptions { Lossless = true }, Ct);
        var key = await scope.ServiceProvider.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", Ct);
        await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Steps.Where(s => s.Id == stepId).ExecuteUpdateAsync(
            set => set.SetProperty(s => s.ImageBlobKey, key).SetProperty(s => s.ImageWidth, image.Width).SetProperty(s => s.ImageHeight, image.Height).SetProperty(s => s.ViewJson, (string?)null),
            Ct);
        return key;
    }

    private async Task<byte[]> WebpAsync(byte[] png)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IImageProcessor>().ProcessAsync(new MemoryStream(png), new ImageProcessingOptions { Lossless = true }, Ct)).Data;
    }

    private async Task<string> StoreAsync(byte[] data)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ContentStore>().StoreAsync(data, "webp", Ct);
    }

    private Task<DateTime?> OrphanedAsync(string key) =>
        GuideData.QueryAsync(app.Factory, db => db.Blobs.Where(b => b.Key == key).Select(b => b.OrphanedUtc).SingleAsync(Ct));

    private Task<bool> ExistsAsync(string key) => app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(key, Ct);

    private Task<byte[]> ReadAsync(string key) => ReadAsync(app.Factory, key);

    private static async Task<byte[]> ReadAsync(NabuAppFactory factory, string key)
    {
        await using var stream = await factory.Services.GetRequiredService<IBlobStore>().OpenReadAsync(key, Ct);
        using var buffer = new MemoryStream();
        await stream!.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }
}
