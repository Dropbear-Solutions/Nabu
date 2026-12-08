using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Recordings;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// ADR 0027 and DEP-13: moves step images saved before v0.5 (<c>guides/{guideId}/{random}.webp</c>) to their content
/// address, a batch at a time. Each batch queues the next one with a cursor, so the work survives restarts and never
/// holds a long transaction. The old files stay until the storage clean-up finds them unreferenced.
/// </summary>
public sealed record RekeyStepImagesJob(Guid After) : IJobPayload
{
    /// <summary>The folder v0.1 stored step images (and their renditions) in.</summary>
    public const string LegacyFolder = "guides";

    public const int BatchSize = 50;

    public static string JobType => "storage.rekey-step-images";
}

internal sealed class RekeyStepImagesJobHandler(
    NabuDbContext db,
    IBlobStore blobs,
    ContentStore content,
    IJobQueue jobs,
    ILogger<RekeyStepImagesJobHandler> logger) : IJobHandler<RekeyStepImagesJob>
{
    public async Task HandleAsync(RekeyStepImagesJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        // Raw SQL so the cursor compares identifiers the way the database orders them. Deleted steps are moved too: they
        // can still be restored.
        var batch = await db.Database
            .SqlQuery<LegacyImage>($"""
                SELECT TOP ({RekeyStepImagesJob.BatchSize}) [Id], [GuideId], [ImageBlobKey] AS [Key]
                FROM [Steps]
                WHERE [Id] > {payload.After} AND [ImageBlobKey] LIKE N'guides/%'
                ORDER BY [Id]
                """)
            .ToListAsync(cancellationToken);

        var moved = 0;
        foreach (var image in batch)
        {
            if (await MoveAsync(image, cancellationToken))
            {
                moved++;
            }
        }

        // Rebuild the renditions in the background: they are stored by image, and the image key just changed.
        foreach (var guideId in batch.Select(i => i.GuideId).Distinct())
        {
            jobs.Enqueue(new RenderStepImagesJob(guideId));
        }

        if (batch.Count == RekeyStepImagesJob.BatchSize)
        {
            jobs.Enqueue(new RekeyStepImagesJob(batch[^1].Id));
        }

        await db.SaveChangesAsync(cancellationToken);
        if (batch.Count > 0)
        {
            logger.LogInformation("Moved {Moved} of {Count} step images to content-addressed storage.", moved, batch.Count);
        }
    }

    private async Task<bool> MoveAsync(LegacyImage image, CancellationToken cancellationToken)
    {
        byte[] data;
        await using (var stored = await blobs.OpenReadAsync(image.Key, cancellationToken))
        {
            if (stored is null)
            {
                logger.LogWarning("The image of step {StepId} ({Key}) is missing from the blob store; it keeps its old key.", image.Id, image.Key);
                return false;
            }

            using var buffer = new MemoryStream();
            await stored.CopyToAsync(buffer, cancellationToken);
            data = buffer.ToArray();
        }

        var extension = Path.GetExtension(image.Key).TrimStart('.');
        var key = await content.StoreAsync(data, extension.Length > 0 ? extension : "webp", cancellationToken);

        // Read the new copy back before pointing the step at it: the old file is the only other copy.
        await using (var copy = await blobs.OpenReadAsync(key, cancellationToken))
        {
            var hash = copy is null ? null : await SHA256.HashDataAsync(copy, cancellationToken);
            if (hash is null || key != BlobKeys.ContentFolder + "/" + Convert.ToHexStringLower(hash) + "." + extension)
            {
                throw new InvalidOperationException($"The content-addressed copy of {image.Key} could not be verified.");
            }
        }

        // Only if the step still shows that image: an editor may have replaced it meanwhile. The row version changes,
        // so an editor with the step open gets one conflict and reloads (ADR 0027).
        var updated = await db.Steps.IgnoreQueryFilters()
            .Where(s => s.Id == image.Id && s.ImageBlobKey == image.Key)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.ImageBlobKey, key), cancellationToken);
        return updated > 0;
    }

    private sealed record LegacyImage(Guid Id, Guid GuideId, string Key);
}

/// <summary>Queues <see cref="RekeyStepImagesJob"/> when steps still have v0.1 image keys and no such job is waiting.</summary>
public sealed class StepImageRekeyScheduler(NabuDbContext db, IJobQueue jobs, ILogger<StepImageRekeyScheduler> logger) : IMaintenanceTask
{
    /// <summary>Runs at start-up (after the migrations) and then hourly, in case a batch failed for good.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var legacy = await db.Steps.IgnoreQueryFilters().AnyAsync(s => s.ImageBlobKey != null && s.ImageBlobKey.StartsWith(RekeyStepImagesJob.LegacyFolder + "/"), cancellationToken);
        if (!legacy || await db.Jobs.AnyAsync(j => j.Type == RekeyStepImagesJob.JobType && (j.Status == JobStatus.Pending || j.Status == JobStatus.Running), cancellationToken))
        {
            return;
        }

        jobs.Enqueue(new RekeyStepImagesJob(Guid.Empty));
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Some step images still have their v0.1 storage keys; moving them to content-addressed storage in the background.");
    }
}
