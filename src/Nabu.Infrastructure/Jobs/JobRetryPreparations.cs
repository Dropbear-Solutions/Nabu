using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Recordings;

namespace Nabu.Infrastructure.Jobs;

/// <summary>
/// NFR-08: a generation that failed for good marked its recording failed (GEN-01), and the job leaves a recording that
/// is not generating alone. Trying it again puts the recording back to generating, so the job makes the guide, as long
/// as its screenshots are still kept (<see cref="RecordingCleanupTask.KeepFailedFor"/>).
/// </summary>
internal sealed class GenerateGuideRetry(NabuDbContext db, IStringLocalizer l) : IJobRetryPreparation
{
    public string JobType => GenerateGuideJob.JobType;

    public async Task<string?> PrepareAsync(string payloadJson, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<GenerateGuideJob>(payloadJson, JobSerializer.Options);
        var status = await db.Recordings.AsNoTracking()
            .Where(r => r.Id == payload!.RecordingId)
            .Select(r => (RecordingStatus?)r.Status)
            .SingleOrDefaultAsync(cancellationToken);
        if (status is null)
        {
            return l["The recording is no longer kept, so its guide cannot be made. Record it again."];
        }

        if (status != RecordingStatus.Failed)
        {
            // Still generating (the job carries on) or done (the job finds nothing to do).
            return null;
        }

        var back = await db.Recordings
            .Where(r => r.Id == payload!.RecordingId && r.Status == RecordingStatus.Failed && db.RecordingEvents.Any(e => e.RecordingId == r.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, RecordingStatus.Generating).SetProperty(r => r.FailureReason, (string?)null), cancellationToken);
        return back == 1 ? null : l["The screenshots of this recording are no longer kept, so its guide cannot be made. Record it again."].Value;
    }
}

/// <summary>
/// NFR-08: an export whose job failed for good was marked failed (EXP-01), and the job leaves a failed export alone.
/// Trying it again queues the export again; the person who asked for it can download it as usual.
/// </summary>
internal sealed class ExportGuideRetry(NabuDbContext db, IStringLocalizer l) : IJobRetryPreparation
{
    public string JobType => ExportGuideJob.JobType;

    public async Task<string?> PrepareAsync(string payloadJson, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<ExportGuideJob>(payloadJson, JobSerializer.Options);
        var status = await db.ExportFiles.AsNoTracking()
            .Where(e => e.Id == payload!.ExportId)
            .Select(e => (ExportStatus?)e.Status)
            .SingleOrDefaultAsync(cancellationToken);
        if (status is null)
        {
            return l["The export is no longer kept; export it again."];
        }

        await db.ExportFiles
            .Where(e => e.Id == payload!.ExportId && e.Status == ExportStatus.Failed)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(e => e.Status, ExportStatus.Queued)
                    .SetProperty(e => e.Progress, 0)
                    .SetProperty(e => e.FailureReason, (string?)null)
                    .SetProperty(e => e.CompletedUtc, (DateTime?)null),
                cancellationToken);
        return null;
    }
}
