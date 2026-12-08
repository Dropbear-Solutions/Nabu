using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Jobs;
using Nabu.Core.Library;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Library;

/// <summary>
/// LIB-09 (ADR 0032): runs with the hourly maintenance. Fails bulk actions that have made no progress for
/// <see cref="FailStuckAfter"/> (their job died without saying why), which also frees the person to start another; and
/// deletes bulk actions a day after they finished (<see cref="BulkAction.Lifetime"/>), with their report and their files.
/// </summary>
internal sealed class BulkActionCleanupTask(
    NabuDbContext db,
    BulkActionService bulk,
    IBlobStore blobs,
    IBulkActionNotifier notifier,
    TimeProvider time,
    ILogger<BulkActionCleanupTask> logger) : IMaintenanceTask
{
    /// <summary>Far longer than a run takes (<see cref="BulkActionJobHandler.TimeBudget"/> and one guide), with its retries.</summary>
    public static readonly TimeSpan FailStuckAfter = TimeSpan.FromHours(1);

    private const int BatchSize = 100;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var stuck = await db.BulkActions.AsNoTracking()
            .Where(a => (a.Status == BulkActionStatus.Queued || a.Status == BulkActionStatus.Running) && a.UpdatedUtc < now - FailStuckAfter)
            .OrderBy(a => a.UpdatedUtc)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var action in stuck)
        {
            if (await bulk.FinishAsync(action, BulkActionStatus.Failed, BulkActionService.GenericFailure, null, null))
            {
                await notifier.BulkActionChangedAsync(action, cancellationToken);
            }

            await bulk.DeletePartsAsync(action.Id, cancellationToken);
        }

        var expired = await db.BulkActions.AsNoTracking()
            .Where(a => a.ExpiresUtc != null && a.ExpiresUtc <= now)
            .OrderBy(a => a.ExpiresUtc)
            .Select(a => new { a.Id, a.BlobKey })
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var action in expired)
        {
            // The files go first: if deleting one fails, the rows are still there to try again.
            await bulk.DeletePartsAsync(action.Id, cancellationToken);
            if (action.BlobKey is { } key)
            {
                await blobs.DeleteAsync(key, cancellationToken);
            }

            await db.BulkActions.Where(a => a.Id == action.Id).ExecuteDeleteAsync(cancellationToken);
        }

        if (stuck.Count + expired.Count > 0)
        {
            logger.LogInformation("Bulk action clean-up: {Stuck} stuck bulk actions failed, {Expired} expired bulk actions deleted.", stuck.Count, expired.Count);
        }
    }
}
