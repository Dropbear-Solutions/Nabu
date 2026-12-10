using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Events;

/// <summary>
/// NFR-08 (ADR 0022): an event whose delivery failed for good (ten tries, about four hours) is not lost. With the hourly
/// maintenance, every event still undelivered <see cref="OutboxOptions.RedeliverAfter"/> after it happened, whose
/// delivery is neither waiting nor running nor failed less than that long ago, is delivered again: its failed delivery
/// job is put back in the queue with its attempts reset, or a delivery is queued if it has none. One server does this
/// at a time, under a lock, so an event never gets two deliveries at once. Every subscriber records a delivery once
/// (the audit log, notifications and webhooks by a unique index on the event, automatic versions by their schedule), so
/// an event delivered again after a partial delivery reaches each of them once. Events older than
/// <see cref="RedeliverWithin"/> are left to the operator (<c>jobs retry</c>).
/// </summary>
internal sealed partial class OutboxRedeliveryTask(
    NabuDbContext db,
    IJobQueue jobs,
    IOptions<OutboxOptions> options,
    TimeProvider time,
    ILogger<OutboxRedeliveryTask> logger) : IMaintenanceTask
{
    public const int BatchSize = 500;

    /// <summary>
    /// Events are delivered again for this long after they happened: an event that can never be delivered is not tried
    /// for ever, and one from long ago (before an upgrade, say) does not notify people out of the blue.
    /// </summary>
    public static readonly TimeSpan RedeliverWithin = TimeSpan.FromDays(30);

    /// <summary>At most this many batches an hour, so a long outage is caught up over a few hours, not in one go.</summary>
    private const int MaxBatches = 10;

    // JSON_VALUE only on JSON (ISJSON first): an encrypted payload of another job type is not.
    private const string CandidatesSql = """
        SELECT TOP (@batch) m.[Id] AS [MessageId], m.[WorkspaceId],
            (SELECT TOP (1) j.[Id] FROM [Jobs] AS j
             WHERE j.[Type] = @type AND j.[Status] = 3
               AND TRY_CONVERT(uniqueidentifier, CASE WHEN ISJSON(j.[PayloadJson]) = 1 THEN JSON_VALUE(j.[PayloadJson], '$.messageId') END) = m.[Id]
             ORDER BY j.[CompletedUtc] DESC) AS [FailedJobId]
        FROM [OutboxMessages] AS m
        WHERE m.[DispatchedUtc] IS NULL AND m.[OccurredUtc] < @cutoff AND m.[OccurredUtc] >= @oldest
          AND NOT EXISTS (
            SELECT 1 FROM [Jobs] AS j
            WHERE j.[Type] = @type
              AND (j.[Status] IN (0, 1) OR (j.[Status] = 3 AND j.[CompletedUtc] >= @cutoff))
              AND TRY_CONVERT(uniqueidentifier, CASE WHEN ISJSON(j.[PayloadJson]) = 1 THEN JSON_VALUE(j.[PayloadJson], '$.messageId') END) = m.[Id])
        ORDER BY m.[OccurredUtc];
        """;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var total = 0;
        for (var batch = 0; batch < MaxBatches; batch++)
        {
            var found = await RedeliverBatchAsync(cancellationToken);
            total += found;
            if (found < BatchSize)
            {
                break;
            }
        }

        if (total > 0)
        {
            LogRedelivered(total);
        }
    }

    /// <summary>Delivers up to <see cref="BatchSize"/> events again; returns how many it found.</summary>
    private Task<int> RedeliverBatchAsync(CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // Another server is at it: it does them.
            var locked = new SqlParameter("@result", SqlDbType.Int) { Direction = ParameterDirection.Output };
            await db.Database.ExecuteSqlRawAsync(
                "EXEC @result = sp_getapplock @Resource = N'nabu-outbox-redelivery', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;",
                [locked],
                ct);
            if ((int)locked.Value < 0)
            {
                return 0;
            }

            var now = time.GetUtcNow().UtcDateTime;
            var candidates = await db.Database.SqlQueryRaw<Candidate>(
                    CandidatesSql,
                    new SqlParameter("@batch", SqlDbType.Int) { Value = BatchSize },
                    new SqlParameter("@type", SqlDbType.NVarChar, 100) { Value = DispatchOutboxMessage.JobType },
                    new SqlParameter("@cutoff", SqlDbType.DateTime2) { Value = now - options.Value.RedeliverAfter },
                    new SqlParameter("@oldest", SqlDbType.DateTime2) { Value = now - RedeliverWithin })
                .ToListAsync(ct);
            if (candidates.Count == 0)
            {
                return 0;
            }

            var failed = candidates.Select(c => c.FailedJobId).OfType<Guid>().ToList();
            if (failed.Count > 0)
            {
                await db.Jobs
                    .Where(j => failed.Contains(j.Id) && j.Status == JobStatus.Failed)
                    .ExecuteUpdateAsync(
                        set => set
                            .SetProperty(j => j.Status, JobStatus.Pending)
                            .SetProperty(j => j.Attempts, 0)
                            .SetProperty(j => j.RunAfterUtc, now)
                            .SetProperty(j => j.CompletedUtc, (DateTime?)null)
                            .SetProperty(j => j.LockedUntilUtc, (DateTime?)null)
                            .SetProperty(j => j.LockedBy, (string?)null),
                        ct);
            }

            // An event with no delivery job at all (it was deleted by hand, say) gets a new one.
            foreach (var candidate in candidates.Where(c => c.FailedJobId is null))
            {
                jobs.Enqueue(new DispatchOutboxMessage(candidate.MessageId), workspaceId: candidate.WorkspaceId);
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return candidates.Count;
        }, cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} events were still undelivered after their delivery failed; they are delivered again.")]
    private partial void LogRedelivered(int count);

    private sealed record Candidate(Guid MessageId, Guid? WorkspaceId, Guid? FailedJobId);
}
