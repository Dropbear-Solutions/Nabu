using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Jobs;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// Exported files are kept for a day (<see cref="ExportFile.Lifetime"/>): this deletes expired files and their
/// records, failed exports a day after they failed, and fails exports whose job died without saying why.
/// </summary>
internal sealed class ExportCleanupTask(
    NabuDbContext db,
    IBlobStore blobs,
    IExportNotifier notifier,
    TimeProvider time,
    ILogger<ExportCleanupTask> logger) : IMaintenanceTask
{
    /// <summary>Longer than every attempt of the job can take, with its lease and back-off.</summary>
    public static readonly TimeSpan FailStuckAfter = TimeSpan.FromHours(2);

    private const int BatchSize = 100;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;

        // NFR-08: an export whose job was tried again is not stuck while that job waits or runs.
        var waiting = await JobPayloads.WaitingIdsAsync(db, ExportGuideJob.JobType, "exportId", cancellationToken);
        var stuck = await db.ExportFiles
            .Where(e => (e.Status == ExportStatus.Queued || e.Status == ExportStatus.Running) && e.CreatedUtc < now - FailStuckAfter && !waiting.Contains(e.Id))
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var export in stuck)
        {
            export.Status = ExportStatus.Failed;
            export.FailureReason = ExportGuideJobHandler.GenericFailure;
            export.CompletedUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var export in stuck)
        {
            await notifier.ExportChangedAsync(export, cancellationToken);
        }

        var expired = await db.ExportFiles.AsNoTracking()
            .Where(e => (e.ExpiresUtc != null && e.ExpiresUtc <= now)
                || (e.Status == ExportStatus.Failed && e.CompletedUtc < now - ExportFile.Lifetime))
            .OrderBy(e => e.CreatedUtc)
            .Select(e => new { e.Id, e.BlobKey })
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var export in expired)
        {
            // The file goes first: if deleting it fails, the record is still there to try again.
            if (export.BlobKey is { } key)
            {
                await blobs.DeleteAsync(key, cancellationToken);
            }

            await db.ExportFiles.Where(e => e.Id == export.Id).ExecuteDeleteAsync(cancellationToken);
        }

        if (stuck.Count + expired.Count > 0)
        {
            logger.LogInformation("Export clean-up: {Stuck} stuck exports failed, {Expired} expired exports deleted.", stuck.Count, expired.Count);
        }
    }
}
