using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// EDT-12 (ADR 0057): every change to a guide's content pushes back when its next automatic version is due, by
/// <see cref="VersionService.QuietPeriod"/>. One job per guide waits at a time: the first change of a quiet guide
/// queues it, later ones only move the time. The bookkeeping is its own table, so the guide's row version (which an
/// open editor holds) does not change. ADR 0074: pages the same way, in a table of their own.
/// </summary>
internal sealed class VersionSubscriber(NabuDbContext db, IJobQueue jobs) : IOutboxSubscriber
{
    public async Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        ItemRef? item = delivered.Event switch
        {
            StepAdded e => ItemRef.Guide(e.GuideId),
            StepEdited e => ItemRef.Guide(e.GuideId),
            StepDeleted e => ItemRef.Guide(e.GuideId),
            StepRestored e => ItemRef.Guide(e.GuideId),
            StepsReordered e => ItemRef.Guide(e.GuideId),
            GuideUpdated e => ItemRef.Guide(e.GuideId),
            GuideVersionRestored e => ItemRef.Guide(e.GuideId),
            PageBlocksChanged e => ItemRef.Page(e.PageId),
            PageUpdated e when e.Fields.Contains("title") => ItemRef.Page(e.PageId),
            PageVersionRestored e => ItemRef.Page(e.PageId),
            _ => null,
        };
        if (item is not { } changed)
        {
            return;
        }

        // The table and key names come from this switch, never from input.
        var (table, key, items) = changed.Type == ItemType.Page
            ? ("PageSnapshotSchedules", "PageId", "Pages")
            : ("GuideSnapshotSchedules", "GuideId", "Guides");
        var due = delivered.OccurredUtc + VersionService.QuietPeriod;
#pragma warning disable EF1002 // Only the fixed names above are put in the SQL; the values are parameters.
        var actions = await db.Database.SqlQueryRaw<string>(
            $"""
            MERGE [{table}] WITH (HOLDLOCK) AS t
            USING (SELECT @item AS [{key}]) AS s ON t.[{key}] = s.[{key}]
            WHEN MATCHED AND t.[DueUtc] < @due THEN
                UPDATE SET [DueUtc] = @due, [LastEditorId] = COALESCE(@editor, t.[LastEditorId])
            WHEN NOT MATCHED AND EXISTS (SELECT 1 FROM [{items}] WHERE [Id] = @item) THEN
                INSERT ([{key}], [DueUtc], [LastEditorId]) VALUES (@item, @due, @editor)
            OUTPUT $action AS [Value];
            """,
            new SqlParameter("@item", SqlDbType.UniqueIdentifier) { Value = changed.Id },
            new SqlParameter("@due", SqlDbType.DateTime2) { Value = due },
            new SqlParameter("@editor", SqlDbType.UniqueIdentifier) { Value = (object?)delivered.ActorUserId ?? DBNull.Value })
            .ToListAsync(cancellationToken);
#pragma warning restore EF1002
        if (actions.Contains("INSERT", StringComparer.Ordinal))
        {
            jobs.Enqueue(new CreateAutomaticVersionJob(changed.Id, changed.Type), due, delivered.WorkspaceId);
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}

/// <summary>
/// EDT-12 (ADR 0057): makes the automatic version of a guide once its editing has been quiet long enough. ADR 0074:
/// of a page when <see cref="Type"/> says so (jobs queued before pages had versions name guides).
/// </summary>
public sealed record CreateAutomaticVersionJob(Guid GuideId, ItemType Type = ItemType.Guide) : IJobPayload
{
    public static string JobType => "guide.automatic-version";
}

internal sealed class CreateAutomaticVersionJobHandler(NabuDbContext db, VersionService versions, Pages.PageVersionService pageVersions, IJobQueue jobs, TimeProvider time) : IJobHandler<CreateAutomaticVersionJob>
{
    public async Task HandleAsync(CreateAutomaticVersionJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(context);
        var id = payload.GuideId;
        var isPage = payload.Type == ItemType.Page;
        var dueUtc = isPage
            ? await db.PageSnapshotSchedules.AsNoTracking().Where(s => s.PageId == id).Select(s => (DateTime?)s.DueUtc).SingleOrDefaultAsync(cancellationToken)
            : await db.GuideSnapshotSchedules.AsNoTracking().Where(s => s.GuideId == id).Select(s => (DateTime?)s.DueUtc).SingleOrDefaultAsync(cancellationToken);
        if (dueUtc is not { } due)
        {
            return;
        }

        if (due > time.GetUtcNow().UtcDateTime)
        {
            // Changed since this job was queued: wait for the quiet that follows the last change.
            await RequeueAsync(payload, due, context.WorkspaceId, cancellationToken);
            return;
        }

        // An unchanged guide or page gets none (it is equal to the last version). One that changed is announced (EXT-03).
        int removed;
        DateTime? later;
        if (isPage)
        {
            var editor = await db.PageSnapshotSchedules.AsNoTracking().Where(s => s.PageId == id).Select(s => s.LastEditorId).SingleOrDefaultAsync(cancellationToken);
            await pageVersions.CreateAutomaticAsync(id, editor, cancellationToken);
            removed = await db.PageSnapshotSchedules.Where(s => s.PageId == id && s.DueUtc == due).ExecuteDeleteAsync(cancellationToken);
            later = await db.PageSnapshotSchedules.AsNoTracking().Where(s => s.PageId == id).Select(s => (DateTime?)s.DueUtc).SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            var editor = await db.GuideSnapshotSchedules.AsNoTracking().Where(s => s.GuideId == id).Select(s => s.LastEditorId).SingleOrDefaultAsync(cancellationToken);
            await versions.CreateAutomaticAsync(id, editor, cancellationToken);
            removed = await db.GuideSnapshotSchedules.Where(s => s.GuideId == id && s.DueUtc == due).ExecuteDeleteAsync(cancellationToken);
            later = await db.GuideSnapshotSchedules.AsNoTracking().Where(s => s.GuideId == id).Select(s => (DateTime?)s.DueUtc).SingleOrDefaultAsync(cancellationToken);
        }

        if (removed == 0 && later is { } next)
        {
            // A change came in while the version was made: its own version is due later.
            await RequeueAsync(payload, next, context.WorkspaceId, cancellationToken);
        }
    }

    private async Task RequeueAsync(CreateAutomaticVersionJob payload, DateTime due, Guid? workspaceId, CancellationToken cancellationToken)
    {
        jobs.Enqueue(payload, due, workspaceId);
        await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>
/// EDT-12 (ADR 0057): before the first change to a guide that has no version yet (one made before versions existed,
/// or imported), keeps how it was, so the history starts from there. Made in a unit of work of its own, which sees the
/// guide as stored, before the change the caller is about to save. Call it outside any transaction of the caller's.
/// </summary>
public sealed partial class VersionBaseline(NabuDbContext db, IServiceScopeFactory scopes, ILogger<VersionBaseline> logger)
{
    public async Task EnsureAsync(Guid guideId, CancellationToken cancellationToken)
    {
        if (await db.GuideVersions.AnyAsync(v => v.GuideId == guideId, cancellationToken))
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<VersionService>()
                .CreateAsync(guideId, GuideVersionKind.Automatic, null, null, null, cancellationToken);
        }
#pragma warning disable CA1031 // The person's change matters more than the starting point of its history.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogBaselineFailed(ex, guideId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The version of guide {GuideId} before its first change could not be kept; its history starts after the change.")]
    private partial void LogBaselineFailed(Exception exception, Guid guideId);
}

/// <summary>
/// EDT-12 (ADR 0057): thins automatic versions so the history stays useful and small: all of the last day, then the
/// last of each day for 30 days, then the last of each week for a year; older automatic ones go. Named, published and
/// restore versions stay, and so does the newest version of every guide. Runs with the hourly maintenance.
/// </summary>
internal sealed class VersionRetentionTask(NabuDbContext db, TimeProvider time, ILogger<VersionRetentionTask> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // ADR 0074: pages' versions are thinned out by the same rule.
        foreach (var (table, key, what) in new[] { ("GuideVersions", "GuideId", "guides"), ("PageVersions", "PageId", "pages") })
        {
            var now = time.GetUtcNow().UtcDateTime;
#pragma warning disable EF1002 // Only the fixed names above are put in the SQL; the values are parameters.
            var deleted = await db.Database.ExecuteSqlRawAsync(
                $"""
                WITH newest AS (
                    SELECT [{key}], MAX([Number]) AS [Number] FROM [{table}] GROUP BY [{key}]
                ),
                ranked AS (
                    SELECT v.[Id], v.[{key}], v.[Number], v.[CreatedUtc],
                           ROW_NUMBER() OVER (
                               PARTITION BY v.[{key}],
                                   CASE WHEN v.[CreatedUtc] >= @month THEN CAST(CONVERT(date, v.[CreatedUtc]) AS datetime2)
                                        ELSE CAST(DATEADD(week, DATEDIFF(week, 0, v.[CreatedUtc]), 0) AS datetime2) END
                               ORDER BY v.[Number] DESC) AS [Rank]
                    FROM [{table}] v
                    WHERE v.[Kind] = 0 AND v.[CreatedUtc] < @day
                )
                DELETE v FROM [{table}] v
                JOIN ranked r ON r.[Id] = v.[Id]
                JOIN newest n ON n.[{key}] = r.[{key}]
                WHERE (r.[Rank] > 1 OR r.[CreatedUtc] < @year) AND r.[Number] < n.[Number];
                """,
                [
                    new SqlParameter("@day", SqlDbType.DateTime2) { Value = now.AddDays(-1) },
                    new SqlParameter("@month", SqlDbType.DateTime2) { Value = now.AddDays(-30) },
                    new SqlParameter("@year", SqlDbType.DateTime2) { Value = now.AddDays(-365) },
                ],
                cancellationToken);
#pragma warning restore EF1002
            if (deleted > 0)
            {
                logger.LogInformation("{Count} automatic versions of {What} thinned out.", deleted, what);
            }
        }
    }
}
