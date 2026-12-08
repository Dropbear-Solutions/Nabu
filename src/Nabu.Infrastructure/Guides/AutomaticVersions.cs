using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// EDT-12 (ADR 0057): every change to a guide's content pushes back when its next automatic version is due, by
/// <see cref="VersionService.QuietPeriod"/>. One job per guide waits at a time: the first change of a quiet guide
/// queues it, later ones only move the time. The bookkeeping is its own table, so the guide's row version (which an
/// open editor holds) does not change.
/// </summary>
internal sealed class VersionSubscriber(NabuDbContext db, IJobQueue jobs) : IOutboxSubscriber
{
    public async Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        Guid? guideId = delivered.Event switch
        {
            StepAdded e => e.GuideId,
            StepEdited e => e.GuideId,
            StepDeleted e => e.GuideId,
            StepRestored e => e.GuideId,
            StepsReordered e => e.GuideId,
            GuideUpdated e => e.GuideId,
            GuideVersionRestored e => e.GuideId,
            _ => null,
        };
        if (guideId is not { } id)
        {
            return;
        }

        var due = delivered.OccurredUtc + VersionService.QuietPeriod;
        var actions = await db.Database.SqlQueryRaw<string>(
            """
            MERGE [GuideSnapshotSchedules] WITH (HOLDLOCK) AS t
            USING (SELECT @guide AS [GuideId]) AS s ON t.[GuideId] = s.[GuideId]
            WHEN MATCHED AND t.[DueUtc] < @due THEN
                UPDATE SET [DueUtc] = @due, [LastEditorId] = COALESCE(@editor, t.[LastEditorId])
            WHEN NOT MATCHED AND EXISTS (SELECT 1 FROM [Guides] WHERE [Id] = @guide) THEN
                INSERT ([GuideId], [DueUtc], [LastEditorId]) VALUES (@guide, @due, @editor)
            OUTPUT $action AS [Value];
            """,
            new SqlParameter("@guide", SqlDbType.UniqueIdentifier) { Value = id },
            new SqlParameter("@due", SqlDbType.DateTime2) { Value = due },
            new SqlParameter("@editor", SqlDbType.UniqueIdentifier) { Value = (object?)delivered.ActorUserId ?? DBNull.Value })
            .ToListAsync(cancellationToken);
        if (actions.Contains("INSERT", StringComparer.Ordinal))
        {
            jobs.Enqueue(new CreateAutomaticVersionJob(id), due);
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}

/// <summary>EDT-12 (ADR 0057): makes the automatic version of a guide once its editing has been quiet long enough.</summary>
public sealed record CreateAutomaticVersionJob(Guid GuideId) : IJobPayload
{
    public static string JobType => "guide.automatic-version";
}

internal sealed class CreateAutomaticVersionJobHandler(NabuDbContext db, VersionService versions, IJobQueue jobs, TimeProvider time) : IJobHandler<CreateAutomaticVersionJob>
{
    public async Task HandleAsync(CreateAutomaticVersionJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var schedule = await db.GuideSnapshotSchedules.AsNoTracking().SingleOrDefaultAsync(s => s.GuideId == payload.GuideId, cancellationToken);
        if (schedule is null)
        {
            return;
        }

        if (schedule.DueUtc > time.GetUtcNow().UtcDateTime)
        {
            // Changed since this job was queued: wait for the quiet that follows the last change.
            await RequeueAsync(payload.GuideId, schedule.DueUtc, cancellationToken);
            return;
        }

        // An unchanged guide gets none (it is equal to the last version). One that changed is announced (EXT-03).
        await versions.CreateAutomaticAsync(payload.GuideId, schedule.LastEditorId, cancellationToken);
        var removed = await db.GuideSnapshotSchedules
            .Where(s => s.GuideId == payload.GuideId && s.DueUtc == schedule.DueUtc)
            .ExecuteDeleteAsync(cancellationToken);
        if (removed == 0 && await db.GuideSnapshotSchedules.AsNoTracking()
                .Where(s => s.GuideId == payload.GuideId)
                .Select(s => (DateTime?)s.DueUtc)
                .SingleOrDefaultAsync(cancellationToken) is { } later)
        {
            // A change came in while the version was made: its own version is due later.
            await RequeueAsync(payload.GuideId, later, cancellationToken);
        }
    }

    private async Task RequeueAsync(Guid guideId, DateTime due, CancellationToken cancellationToken)
    {
        jobs.Enqueue(new CreateAutomaticVersionJob(guideId), due);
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
        var now = time.GetUtcNow().UtcDateTime;
        var deleted = await db.Database.ExecuteSqlRawAsync(
            """
            WITH newest AS (
                SELECT [GuideId], MAX([Number]) AS [Number] FROM [GuideVersions] GROUP BY [GuideId]
            ),
            ranked AS (
                SELECT v.[Id], v.[GuideId], v.[Number], v.[CreatedUtc],
                       ROW_NUMBER() OVER (
                           PARTITION BY v.[GuideId],
                               CASE WHEN v.[CreatedUtc] >= @month THEN CAST(CONVERT(date, v.[CreatedUtc]) AS datetime2)
                                    ELSE CAST(DATEADD(week, DATEDIFF(week, 0, v.[CreatedUtc]), 0) AS datetime2) END
                           ORDER BY v.[Number] DESC) AS [Rank]
                FROM [GuideVersions] v
                WHERE v.[Kind] = 0 AND v.[CreatedUtc] < @day
            )
            DELETE v FROM [GuideVersions] v
            JOIN ranked r ON r.[Id] = v.[Id]
            JOIN newest n ON n.[GuideId] = r.[GuideId]
            WHERE (r.[Rank] > 1 OR r.[CreatedUtc] < @year) AND r.[Number] < n.[Number];
            """,
            [
                new SqlParameter("@day", SqlDbType.DateTime2) { Value = now.AddDays(-1) },
                new SqlParameter("@month", SqlDbType.DateTime2) { Value = now.AddDays(-30) },
                new SqlParameter("@year", SqlDbType.DateTime2) { Value = now.AddDays(-365) },
            ],
            cancellationToken);
        if (deleted > 0)
        {
            logger.LogInformation("{Count} automatic versions of guides thinned out.", deleted);
        }
    }
}
