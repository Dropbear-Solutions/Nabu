using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Recordings;

/// <summary>
/// CAP-08 housekeeping: screenshots of a recording are only kept until its guide exists. This removes uploads that
/// were never completed, leftovers of failed generations, and old recording records.
/// </summary>
internal sealed class RecordingCleanupTask(NabuDbContext db, IBlobStore blobs, TimeProvider time, ILogger<RecordingCleanupTask> logger) : IMaintenanceTask
{
    public static readonly TimeSpan AbandonUploadsAfter = TimeSpan.FromHours(24);
    public static readonly TimeSpan FailGenerationAfter = TimeSpan.FromHours(6);
    public static readonly TimeSpan KeepRecordsFor = TimeSpan.FromDays(30);
    private const int BatchSize = 50;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;

        // A generation job that died without recording why (for example its worker stopped on the final attempt).
        var stuck = await db.Recordings
            .Where(r => r.Status == RecordingStatus.Generating && r.CompletedUtc < now - FailGenerationAfter)
            .ExecuteUpdateAsync(
                set => set.SetProperty(r => r.Status, RecordingStatus.Failed).SetProperty(r => r.FailureReason, GenerateGuideJobHandler.GenericFailure),
                cancellationToken);

        var abandoned = await db.Recordings.AsNoTracking()
            .Where(r => r.Status == RecordingStatus.Uploading && r.StartedUtc < now - AbandonUploadsAfter)
            .OrderBy(r => r.StartedUtc)
            .Select(r => r.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var id in abandoned)
        {
            await RecordingStorage.DeleteEventsAsync(db, blobs, id, cancellationToken);
            await db.Recordings.Where(r => r.Id == id && r.Status == RecordingStatus.Uploading).ExecuteDeleteAsync(cancellationToken);
        }

        // Events left behind by a failed generation, or by a worker that stopped right after saving the guide.
        var finished = await db.Recordings.AsNoTracking()
            .Where(r => (r.Status == RecordingStatus.Complete || r.Status == RecordingStatus.Failed) && db.RecordingEvents.Any(e => e.RecordingId == r.Id))
            .Select(r => new { r.Id, r.Status })
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var recording in finished)
        {
            // Screenshots a failed generation stored for a guide that was never saved are left to the storage clean-up.
            await RecordingStorage.DeleteEventsAsync(db, blobs, recording.Id, cancellationToken);
        }

        var removed = await db.Recordings
            .Where(r => (r.Status == RecordingStatus.Complete || r.Status == RecordingStatus.Failed)
                && r.StartedUtc < now - KeepRecordsFor
                && !db.RecordingEvents.Any(e => e.RecordingId == r.Id))
            .ExecuteDeleteAsync(cancellationToken);

        if (stuck + abandoned.Count + finished.Count + removed > 0)
        {
            logger.LogInformation(
                "Recording clean-up: {Stuck} stuck generations failed, {Abandoned} abandoned uploads deleted, {Finished} finished recordings cleared, {Removed} old records removed.",
                stuck, abandoned.Count, finished.Count, removed);
        }
    }
}
