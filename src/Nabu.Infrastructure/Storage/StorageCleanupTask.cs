using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Storage;

/// <summary>When the storage clean-up last listed every blob, so that it does so about once a day.</summary>
internal sealed class StorageSweepSchedule
{
    public DateTime? LastSweepUtc { get; set; }
}

/// <summary>
/// Removes stored screenshots of internal systems that no one can see any more, about once a day: content-addressed
/// images and renditions nothing has shown for <see cref="OrphanGracePeriod"/> (ADR 0027, 0028), and files nothing in
/// the database refers to that were last written more than a day ago (what a crash between writing a file and saving
/// its row leaves behind, and v0.1 image files once they have moved). Only the folders Nabu writes are swept. Deleted
/// guides leave the database when their time in the trash ends (<see cref="Library.TrashPurgeTask"/>, ADR 0031); their
/// images go here once nothing else shows them.
/// </summary>
internal sealed class StorageCleanupTask(
    NabuDbContext db,
    IBlobStore blobs,
    IStepImageRenderer renderer,
    StorageSweepSchedule schedule,
    TimeProvider time,
    ILogger<StorageCleanupTask> logger) : IMaintenanceTask
{
    /// <summary>
    /// A blob younger than this may belong to work in progress (an upload, a generation, an export); a stored image or
    /// rendition must have been unused for this long before it is deleted.
    /// </summary>
    public static readonly TimeSpan OrphanGracePeriod = TimeSpan.FromDays(1);

    public static readonly TimeSpan SweepInterval = TimeSpan.FromDays(1);

    /// <summary>The folders Nabu writes. Anything else under the storage root is left alone.</summary>
    public static readonly IReadOnlyList<string> Folders =
    [
        BlobKeys.ContentFolder + "/", ImageRendition.Folder + "/", RekeyStepImagesJob.LegacyFolder + "/", "exports/", "recordings/", "logos/", "avatars/",
    ];

    private const int KeyBatchSize = 500;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (schedule.LastSweepUtc is { } last && now - last < SweepInterval)
        {
            return;
        }

        schedule.LastSweepUtc = now;
        var swept = await SweepAsync(now, cancellationToken);
        if (swept > 0)
        {
            logger.LogInformation("Storage clean-up: {Swept} unused files deleted.", swept);
        }
    }

    /// <summary>Deletes stored images, renditions and files nothing uses any more.</summary>
    public async Task<int> SweepAsync(DateTime now, CancellationToken cancellationToken) =>
        await SweepContentAsync(now, cancellationToken)
        + await SweepRenditionsAsync(now, cancellationToken)
        + await SweepFilesAsync(now, cancellationToken);

    /// <summary>
    /// ADR 0027: content-addressed images. A blob is marked when the sweep first finds no step showing it, unmarked if
    /// one does again, and deleted when still unused <see cref="OrphanGracePeriod"/> after it was marked. EDT-12 (ADR
    /// 0057): a version that keeps a screenshot counts as showing it; PAG-05 (ADR 0074): so does a page template.
    /// </summary>
    public async Task<int> SweepContentAsync(DateTime now, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE b SET [OrphanedUtc] = NULL FROM [Blobs] AS b
            WHERE b.[OrphanedUtc] IS NOT NULL AND (EXISTS (SELECT 1 FROM [Steps] AS s WHERE s.[ImageBlobKey] = b.[Key])
                OR EXISTS (SELECT 1 FROM [Steps] AS s WHERE s.[OriginalBlobKey] = b.[Key])
                OR EXISTS (SELECT 1 FROM [GuideVersionImages] AS v WHERE v.[BlobKey] = b.[Key] AND v.[KeepsBlob] = 1)
                OR EXISTS (SELECT 1 FROM [PageBlocks] AS p WHERE p.[FileKey] = b.[Key])
                OR EXISTS (SELECT 1 FROM [WorkspacePageTemplateFiles] AS t WHERE t.[FileKey] = b.[Key])
                OR EXISTS (SELECT 1 FROM [PageVersionFiles] AS pv WHERE pv.[FileKey] = b.[Key]));
            UPDATE b SET [OrphanedUtc] = {now} FROM [Blobs] AS b
            WHERE b.[OrphanedUtc] IS NULL AND NOT EXISTS (SELECT 1 FROM [Steps] AS s WHERE s.[ImageBlobKey] = b.[Key])
                AND NOT EXISTS (SELECT 1 FROM [Steps] AS s WHERE s.[OriginalBlobKey] = b.[Key])
                AND NOT EXISTS (SELECT 1 FROM [GuideVersionImages] AS v WHERE v.[BlobKey] = b.[Key] AND v.[KeepsBlob] = 1)
                AND NOT EXISTS (SELECT 1 FROM [PageBlocks] AS p WHERE p.[FileKey] = b.[Key])
                AND NOT EXISTS (SELECT 1 FROM [WorkspacePageTemplateFiles] AS t WHERE t.[FileKey] = b.[Key])
                AND NOT EXISTS (SELECT 1 FROM [PageVersionFiles] AS pv WHERE pv.[FileKey] = b.[Key]);
            """,
            cancellationToken);

        var cutoff = now - OrphanGracePeriod;
        var candidates = await db.Blobs.AsNoTracking().Where(b => b.OrphanedUtc <= cutoff).Select(b => b.Key).ToListAsync(cancellationToken);
        var deleted = 0;
        foreach (var key in candidates)
        {
            if (await DeleteContentAsync(key, cutoff, requireRegistration: true, cancellationToken))
            {
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>
    /// Deletes a content-addressed blob if it is still unused, holding a lock on its registration (or on the gap where
    /// it would be) until the file is gone, so <see cref="ContentStore"/> cannot claim it half-way (ADR 0027).
    /// </summary>
    private Task<bool> DeleteContentAsync(string key, DateTime cutoff, bool requireRegistration, CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var registered = await db.Database
                .SqlQuery<DateTime?>($"SELECT [OrphanedUtc] AS [Value] FROM [Blobs] WITH (UPDLOCK, HOLDLOCK) WHERE [Key] = {key}")
                .ToListAsync(ct);
            var unused = registered.Count == 0
                ? !requireRegistration
                : registered[0] is { } orphaned && orphaned <= cutoff;
            if (!unused
                || await db.Steps.IgnoreQueryFilters().AnyAsync(s => s.ImageBlobKey == key || s.OriginalBlobKey == key, ct)
                || await db.GuideVersionImages.AnyAsync(v => v.BlobKey == key && v.KeepsBlob, ct)
                || await db.PageBlocks.AnyAsync(p => p.FileKey == key, ct)
                || await db.WorkspacePageTemplateFiles.AnyAsync(t => t.FileKey == key, ct)
                || await db.PageVersionFiles.AnyAsync(v => v.FileKey == key, ct))
            {
                await transaction.RollbackAsync(ct);
                return false;
            }

            await blobs.DeleteAsync(key, ct);
            await db.Blobs.Where(b => b.Key == key).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }, cancellationToken);

    /// <summary>
    /// ADR 0028: renditions no step shows any more, or made by an older renderer, are marked, then deleted with their
    /// rows once still unused <see cref="OrphanGracePeriod"/> later. Each render writes its own file, so a file is only
    /// ever deleted together with the row that names it. GEN-07 (ADR 0074): an image block of a page shows its image
    /// as a step does.
    /// </summary>
    public async Task<int> SweepRenditionsAsync(DateTime now, CancellationToken cancellationToken)
    {
        var version = renderer.Version;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE r SET [OrphanedUtc] = NULL FROM [ImageRenditions] AS r
            WHERE r.[OrphanedUtc] IS NOT NULL AND r.[RendererVersion] = {version}
                AND (EXISTS (SELECT 1 FROM [Steps] AS s WHERE s.[ImageSourceHash] = r.[SourceHash])
                    OR EXISTS (SELECT 1 FROM [PageBlocks] AS p WHERE p.[ImageSourceHash] = r.[SourceHash]));
            UPDATE r SET [OrphanedUtc] = {now} FROM [ImageRenditions] AS r
            WHERE r.[OrphanedUtc] IS NULL AND (r.[RendererVersion] <> {version}
                OR (NOT EXISTS (SELECT 1 FROM [Steps] AS s WHERE s.[ImageSourceHash] = r.[SourceHash])
                    AND NOT EXISTS (SELECT 1 FROM [PageBlocks] AS p WHERE p.[ImageSourceHash] = r.[SourceHash])));
            """,
            cancellationToken);

        var cutoff = now - OrphanGracePeriod;
        var keys = await db.Database
            .SqlQuery<string>(
                $"""
                DELETE r OUTPUT deleted.[BlobKey] AS [Value] FROM [ImageRenditions] AS r
                WHERE r.[OrphanedUtc] <= {cutoff} AND (r.[RendererVersion] <> {version}
                    OR (NOT EXISTS (SELECT 1 FROM [Steps] AS s WHERE s.[ImageSourceHash] = r.[SourceHash])
                        AND NOT EXISTS (SELECT 1 FROM [PageBlocks] AS p WHERE p.[ImageSourceHash] = r.[SourceHash])))
                """)
            .ToListAsync(cancellationToken);
        foreach (var key in keys)
        {
            await blobs.DeleteAsync(key, cancellationToken);
        }

        return keys.Count;
    }

    /// <summary>Deletes files, older than <see cref="OrphanGracePeriod"/>, that no row refers to.</summary>
    public async Task<int> SweepFilesAsync(DateTime now, CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var folder in Folders)
        {
            var candidates = new List<string>();
            await foreach (var blob in blobs.ListAsync(folder, cancellationToken))
            {
                if (blob.LastModifiedUtc < now - OrphanGracePeriod)
                {
                    candidates.Add(blob.Key);
                }
            }

            foreach (var batch in candidates.Chunk(KeyBatchSize))
            {
                var referenced = (await ReferencedAsync(batch, cancellationToken)).ToHashSet(StringComparer.Ordinal);
                foreach (var key in batch.Where(k => !referenced.Contains(k)))
                {
                    // A content-addressed file without a registration: stored by a save that then failed. Deleted under
                    // the same lock as above, in case it is being stored again right now.
                    if (BlobKeys.IsContent(key))
                    {
                        if (await DeleteContentAsync(key, now - OrphanGracePeriod, requireRegistration: false, cancellationToken))
                        {
                            deleted++;
                        }

                        continue;
                    }

                    await blobs.DeleteAsync(key, cancellationToken);
                    deleted++;
                }
            }
        }

        return deleted;
    }

    /// <summary>Which of <paramref name="keys"/> a row refers to, in any table that holds blob keys.</summary>
    private async Task<List<string>> ReferencedAsync(string[] keys, CancellationToken cancellationToken)
    {
        var referenced = new List<string>();
        referenced.AddRange(await db.Blobs.Where(b => keys.Contains(b.Key)).Select(b => b.Key).ToListAsync(cancellationToken));
        referenced.AddRange(await db.Steps.IgnoreQueryFilters().Where(s => keys.Contains(s.ImageBlobKey)).Select(s => s.ImageBlobKey!).ToListAsync(cancellationToken));
        referenced.AddRange(await db.Steps.IgnoreQueryFilters().Where(s => keys.Contains(s.OriginalBlobKey)).Select(s => s.OriginalBlobKey!).ToListAsync(cancellationToken));
        referenced.AddRange(await db.GuideVersionImages.Where(v => v.KeepsBlob && keys.Contains(v.BlobKey)).Select(v => v.BlobKey).ToListAsync(cancellationToken));
        referenced.AddRange(await db.PageBlocks.Where(p => p.FileKey != null && keys.Contains(p.FileKey)).Select(p => p.FileKey!).ToListAsync(cancellationToken));
        referenced.AddRange(await db.WorkspacePageTemplateFiles.Where(t => keys.Contains(t.FileKey)).Select(t => t.FileKey).ToListAsync(cancellationToken));
        referenced.AddRange(await db.PageVersionFiles.Where(v => keys.Contains(v.FileKey)).Select(v => v.FileKey).ToListAsync(cancellationToken));
        referenced.AddRange(await db.ImageRenditions.Where(r => keys.Contains(r.BlobKey)).Select(r => r.BlobKey).ToListAsync(cancellationToken));
        referenced.AddRange(await db.ExportFiles.Where(e => keys.Contains(e.BlobKey)).Select(e => e.BlobKey!).ToListAsync(cancellationToken));

        // LIB-09: a bulk export's zip, and each guide's export while it runs (exports/bulk/).
        referenced.AddRange(await db.BulkActions.Where(a => keys.Contains(a.BlobKey)).Select(a => a.BlobKey!).ToListAsync(cancellationToken));
        referenced.AddRange(await db.BulkActionItems.Where(i => keys.Contains(i.PartBlobKey)).Select(i => i.PartBlobKey!).ToListAsync(cancellationToken));
        referenced.AddRange(await db.RecordingEvents.Where(e => keys.Contains(e.ImageBlobKey)).Select(e => e.ImageBlobKey!).ToListAsync(cancellationToken));
        referenced.AddRange(await db.Workspaces.Where(w => keys.Contains(w.LogoBlobKey)).Select(w => w.LogoBlobKey!).ToListAsync(cancellationToken));
        referenced.AddRange(await db.Users.Where(u => keys.Contains(u.AvatarBlobKey)).Select(u => u.AvatarBlobKey!).ToListAsync(cancellationToken));
        return referenced;
    }
}
