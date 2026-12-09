using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Storage;

/// <summary>
/// Hardening for stored screenshots: the images of guides that left the trash are removed once nothing shows them,
/// files nothing refers to are swept, and the Data Protection key ring is encrypted along with the blobs (SEC-10).
/// </summary>
public sealed class StorageCleanupTests(SqlServerFixture sql)
{
    private const string Owner = "owner@example.com";

    [Fact]
    public async Task Deleted_guides_are_removed_once_their_retention_has_passed_and_their_images_once_nothing_shows_them()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var expired = await factory.CreateGuideAsync(Owner, "Deleted long ago", uniqueImage: true);
        var sharing = await factory.CreateGuideAsync(Owner, "Shows the same picture as a guide deleted last week");
        var recent = await factory.CreateGuideAsync(Owner, "Deleted last week");
        sharing.ImageKey.Should().Be(recent.ImageKey, "identical screenshots are stored once");

        // Everything a guide can own on disk: the original, its renditions and an export; and a recording of it.
        List<string> renditions;
        string exportKey;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            var media = scope.ServiceProvider.GetRequiredService<GuideMediaService>();
            var step = await db.Steps.SingleAsync(s => s.Id == expired.ImageStepId, Ct);
            renditions = [(await media.EnsureRenditionAsync(step, RenditionSizes.Full, Ct))!.BlobKey];
            exportKey = $"exports/{expired.Id:N}/{Guid.NewGuid():N}.zip";
            await scope.ServiceProvider.GetRequiredService<IBlobStore>().PutAsync(exportKey, new MemoryStream([1, 2, 3]), Ct);
            db.ExportFiles.Add(new ExportFile { GuideId = expired.Id, RequestedByUserId = ownerId, Format = ExportFormat.Markdown, Status = ExportStatus.Succeeded, BlobKey = exportKey, CreatedUtc = DateTime.UtcNow, ExpiresUtc = DateTime.UtcNow.AddDays(1) });
            var workspaceId = await db.Guides.Where(g => g.Id == expired.Id).Select(g => g.WorkspaceId).SingleAsync(Ct);
            db.Recordings.Add(new Recording { WorkspaceId = workspaceId, UserId = ownerId, Status = RecordingStatus.Complete, StartedUtc = DateTime.UtcNow, GuideId = expired.Id });
            await db.SaveChangesAsync(Ct);
        }

        // LIB-08: both are in the trash, one past the 30 days of retention (ADR 0031).
        await factory.BackdateAsync(await factory.TrashGuideAsync(expired.Id, ownerId), DateTime.UtcNow.AddDays(-31));
        await factory.BackdateAsync(await factory.TrashGuideAsync(recent.Id, ownerId), DateTime.UtcNow.AddDays(-7));

        await factory.PurgeTrashAsync();

        (await GuideData.QueryAsync(factory, db => db.Guides.Select(g => g.Id).ToListAsync(Ct))).Should().BeEquivalentTo([recent.Id, sharing.Id]);
        (await GuideData.QueryAsync(factory, db => db.Steps.IgnoreQueryFilters().AnyAsync(s => s.GuideId == expired.Id, Ct))).Should().BeFalse();
        (await GuideData.QueryAsync(factory, db => db.ExportFiles.AnyAsync(e => e.GuideId == expired.Id, Ct))).Should().BeFalse();
        (await GuideData.QueryAsync(factory, db => db.Recordings.SingleAsync(Ct))).GuideId.Should().BeNull("the recording only loses its link to the guide");
        (await ExistsAsync(factory, exportKey)).Should().BeFalse("an export belongs to its guide alone");
        factory.Logs.AllText.Should().Contain($"(Guide {expired.Id}) removed for good (retention) with 1 guides and 1 export files.");

        // ADR 0027 and 0028: the image and renditions are kept for a day after nothing shows them, then deleted.
        await factory.SweepImagesAsync(DateTime.UtcNow);
        (await ExistsAsync(factory, expired.ImageKey)).Should().BeTrue();
        await factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));
        foreach (var key in renditions.Append(expired.ImageKey))
        {
            (await ExistsAsync(factory, key)).Should().BeFalse($"{key} belonged to the purged guide");
        }

        (await ExistsAsync(factory, recent.ImageKey)).Should().BeTrue("a guide deleted a week ago is kept for its retention, and another guide shows the same picture");
        (await GuideData.QueryAsync(factory, db => db.Blobs.AnyAsync(b => b.Key == expired.ImageKey, Ct))).Should().BeFalse("the registration goes with the file");
    }

    [Fact]
    public async Task Old_files_nothing_refers_to_are_swept_and_everything_else_is_kept()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var guide = await factory.CreateGuideAsync(Owner);
        var undoable = await factory.CreateGuideAsync(Owner, "Has a deleted step", uniqueImage: true);
        await GuideData.ExecuteAsync(factory, db => db.Steps.Where(s => s.Id == undoable.ImageStepId).ExecuteUpdateAsync(set => set.SetProperty(s => s.DeletedUtc, DateTime.UtcNow), Ct));

        // v0.1 image files no step uses any more (moved, or of a guide that is gone), a content file a failed save left
        // behind, an export and a profile picture nothing refers to.
        var orphan = $"guides/{guide.Id:N}/{Guid.NewGuid():N}.webp";
        var orphanOfGoneGuide = $"guides/{Guid.NewGuid():N}/{Guid.NewGuid():N}.webp";
        var orphanContent = $"sha256/{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}.webp";
        var orphanRendition = $"renditions/{Guid.NewGuid():N}.webp";
        var orphanExport = $"exports/{guide.Id:N}/{Guid.NewGuid():N}.pdf";
        var orphanAvatar = $"avatars/{ownerId:N}/{Guid.NewGuid():N}.webp";
        var young = $"guides/{guide.Id:N}/{Guid.NewGuid():N}.webp";
        var unknownFolder = $"backups/{Guid.NewGuid():N}/{Guid.NewGuid():N}.bin";
        string[] orphans = [orphan, orphanOfGoneGuide, orphanContent, orphanRendition, orphanExport, orphanAvatar];
        foreach (var key in orphans.Append(young).Append(unknownFolder))
        {
            await PutAsync(factory, key);
        }

        foreach (var key in orphans.Append(guide.ImageKey).Append(undoable.ImageKey).Append(unknownFolder))
        {
            MakeOld(factory, key);
        }

        await RunCleanupAsync(factory);

        foreach (var key in orphans)
        {
            (await ExistsAsync(factory, key)).Should().BeFalse($"nothing refers to {key}");
        }

        (await ExistsAsync(factory, guide.ImageKey)).Should().BeTrue("a step refers to it");
        (await ExistsAsync(factory, undoable.ImageKey)).Should().BeTrue("a deleted step can still be undone");
        (await ExistsAsync(factory, young)).Should().BeTrue("a new file may belong to work in progress");
        (await ExistsAsync(factory, unknownFolder)).Should().BeTrue("only the folders Nabu writes are swept");
        factory.Logs.AllText.Should().Contain("Storage clean-up: 6 unused files deleted.");

        // The sweep lists every file, so it runs about once a day, not at every hourly run.
        var later = $"guides/{guide.Id:N}/{Guid.NewGuid():N}.webp";
        await PutAsync(factory, later);
        MakeOld(factory, later);
        await RunCleanupAsync(factory);
        (await ExistsAsync(factory, later)).Should().BeTrue();
    }

    [Fact]
    public async Task With_storage_encryption_on_the_key_ring_is_encrypted_and_only_the_same_key_opens_it()
    {
        // Started three times on the same database: a name of its own, which no factory drops.
        var connection = sql.ConnectionStringFor(SqlServerFixture.NewDatabaseName());
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        byte[] protectedValue;
        List<string> ring;
        await using (var first = Encrypted(new NabuAppFactory(connection), key))
        {
            protectedValue = first.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("a server secret"u8.ToArray());
            ring = await KeyRingAsync(first);
        }

        ring.Should().NotBeEmpty().And.OnlyContain(xml => xml.Contains("<nabuEncryptedKey", StringComparison.Ordinal) && !xml.Contains("<masterKey", StringComparison.Ordinal));

        await using (var restarted = Encrypted(new NabuAppFactory(connection), key))
        {
            restarted.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(protectedValue)
                .Should().Equal("a server secret"u8.ToArray());
        }

        await using (var wrongKey = Encrypted(new NabuAppFactory(connection), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))))
        {
            var unprotect = () => wrongKey.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(protectedValue);
            unprotect.Should().Throw<CryptographicException>();
        }
    }

    [Fact]
    public async Task Without_storage_encryption_the_key_ring_is_stored_as_before()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect([1]);

        (await KeyRingAsync(factory)).Should().NotBeEmpty().And.OnlyContain(xml => xml.Contains("<masterKey", StringComparison.Ordinal));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NabuAppFactory Encrypted(NabuAppFactory factory, string key)
    {
        factory.Settings["Storage:Encryption:Enabled"] = "true";
        factory.Settings["Storage:Encryption:Key"] = key;
        return factory;
    }

    private static Task<List<string>> KeyRingAsync(NabuAppFactory factory) =>
        GuideData.QueryAsync(factory, db => db.DataProtectionKeys.Select(k => k.Xml!).ToListAsync(Ct));

    private static async Task RunCleanupAsync(NabuAppFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<IMaintenanceTask>().Single(t => t.GetType().Name == "StorageCleanupTask").RunAsync(Ct);
    }

    private static async Task PutAsync(NabuAppFactory factory, string key) =>
        await factory.Services.GetRequiredService<IBlobStore>().PutAsync(key, new MemoryStream([1, 2, 3]), Ct);

    private static Task<bool> ExistsAsync(NabuAppFactory factory, string key) =>
        factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(key, Ct);

    private static void MakeOld(NabuAppFactory factory, string key) =>
        File.SetLastWriteTimeUtc(Path.Combine(factory.BlobRoot, key), DateTime.UtcNow.AddDays(-2));
}
