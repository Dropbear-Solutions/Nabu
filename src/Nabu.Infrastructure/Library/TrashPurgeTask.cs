using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Library;

/// <summary>
/// LIB-08 (ADR 0031): removes for good what has been in the trash longer than its workspace keeps deleted items
/// (<c>TrashRetentionDays</c>, or <see cref="StorageOptions.DeletedGuideRetentionDays"/> when the workspace has no
/// setting of its own). Oldest first, so items deleted on their own from a folder leave before the folder. Runs with
/// the other maintenance tasks, about once an hour.
/// </summary>
internal sealed class TrashPurgeTask(
    NabuDbContext db,
    TrashService trash,
    IOptions<StorageOptions> options,
    TimeProvider time,
    ILogger<TrashPurgeTask> logger) : IMaintenanceTask
{
    private const int BatchSize = 50;

    /// <summary>How long one run may work before leaving the rest for the next.</summary>
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMinutes(2);

    public async Task RunAsync(CancellationToken cancellationToken) => await PurgeExpiredAsync(cancellationToken);

    /// <summary>Purges expired entries; returns how many.</summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var purged = 0;
        var skipped = new HashSet<Guid>();
        while (time.GetElapsedTime(started) < TimeBudget)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var serverDefault = options.Value.DeletedGuideRetentionDays;
            var expired = await (from e in db.TrashEntries.AsNoTracking()
                                 join w in db.Workspaces.AsNoTracking() on e.WorkspaceId equals w.Id
                                 where e.DeletedUtc <= now.AddDays(-(w.TrashRetentionDays ?? serverDefault)) && !skipped.Contains(e.Id)
                                 orderby e.DeletedUtc, e.Id
                                 select e.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (expired.Count == 0)
            {
                break;
            }

            foreach (var id in expired)
            {
                var outcome = await trash.PurgeAsync(id, actorUserId: null, PurgeReasons.Retention, cancellationToken);
                if (outcome == PurgeOutcome.Purged)
                {
                    purged++;
                }
                else if (outcome == PurgeOutcome.Blocked)
                {
                    // An older entry inside the folder is still there (its purge failed, or it was restored and
                    // deleted again); this folder goes once that one has.
                    skipped.Add(id);
                    logger.LogWarning("Trash entry {EntryId} waits for older entries inside it to be purged first.", id);
                }
            }
        }

        if (purged > 0)
        {
            logger.LogInformation("Trash: {Purged} deleted items removed for good after their retention.", purged);
        }

        return purged;
    }
}
