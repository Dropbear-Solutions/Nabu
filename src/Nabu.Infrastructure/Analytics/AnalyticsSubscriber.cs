using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Core.Analytics;
using Nabu.Core.Events;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;

namespace Nabu.Infrastructure.Analytics;

/// <summary>
/// ANL-01 to ANL-03 and ANL-06 (ADR 0063, amended by ADR 0080): the only writer of readings. For each
/// <see cref="ItemViewed"/> the outbox delivers, it writes the reading, its day's count and the item's total in one
/// transaction, once: the reading keeps the outbox message's ID, so a delivery repeated after a failure counts nothing
/// again. It applies the workspace's analytics as they are now, not as they were when the guide was read: a workspace
/// that has since stopped naming readers gets the reading without the name, one that turned analytics off gets
/// nothing. The same reader again within <see cref="ViewRecorder.RepeatWindow"/> counts once, whichever reading is
/// delivered first.
/// </summary>
internal sealed class AnalyticsSubscriber(NabuDbContext db, IOptions<AnalyticsOptions> options) : IOutboxSubscriber
{
    public async Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        if (delivered.Event is not ItemViewed viewed || delivered.WorkspaceId is not { } workspaceId)
        {
            return;
        }

        var tables = ViewTables.Of(viewed.ItemType);
        var mode = await ViewRecorder.ModeAsync(db, options.Value, workspaceId, cancellationToken);
        if (mode is null or AnalyticsMode.Off)
        {
            return;
        }

        var viewedUtc = DateTime.SpecifyKind(viewed.ViewedUtc, DateTimeKind.Utc);
        var day = DateOnly.FromDateTime(viewedUtc);

        // ANL-02: still a member, in a workspace that still names its readers.
        Guid? named = mode == AnalyticsMode.Named && viewed.ReaderUserId is { } userId
            && await db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId, cancellationToken)
            ? userId
            : null;
        var (modeColumn, modeValue) = tables.HasMode ? (", [Mode]", ", {8}") : (string.Empty, string.Empty);

        // Counted once: not if this message was counted before, nor if the same reader read the item within the window
        // either side (whichever reading is delivered first counts). The locks make two deliveries at once wait for
        // each other. A new reader of the day adds to the day's readers. The tables' names are the item kind's own
        // (never anything the event said); every value is a parameter.
        var sql = FormattableStringFactory.Create(
            $$"""
            IF NOT EXISTS (SELECT 1 FROM [{{tables.Readings}}] WITH (UPDLOCK, HOLDLOCK) WHERE [EventId] = {9})
                AND NOT EXISTS (SELECT 1 FROM [{{tables.Readings}}] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [{{tables.ItemColumn}}] = {0} AND [VisitorHash] = {3} AND [ViewedUtc] >= {10} AND [ViewedUtc] <= {11})
            BEGIN
                DECLARE @visitor int = CASE WHEN EXISTS (SELECT 1 FROM [{{tables.Readings}}]
                    WHERE [{{tables.ItemColumn}}] = {0} AND [VisitorHash] = {3} AND [ViewedUtc] >= {6}) THEN 0 ELSE 1 END;
                INSERT INTO [{{tables.Readings}}] ([{{tables.ItemColumn}}], [WorkspaceId], [ViewedUtc], [VisitorHash], [UserId], [Source], [EventId]{{modeColumn}})
                VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {9}{{modeValue}});
                UPDATE [{{tables.Days}}] WITH (UPDLOCK, HOLDLOCK) SET [Views] = [Views] + 1, [Visitors] = [Visitors] + @visitor
                WHERE [{{tables.ItemColumn}}] = {0} AND [Day] = {7};
                IF @@ROWCOUNT = 0
                    INSERT INTO [{{tables.Days}}] ([{{tables.ItemColumn}}], [Day], [WorkspaceId], [Views], [Visitors]) VALUES ({0}, {7}, {1}, 1, @visitor);
                UPDATE [{{tables.Totals}}] WITH (UPDLOCK, HOLDLOCK)
                SET [Views] = [Views] + 1, [LastViewedUtc] = CASE WHEN [LastViewedUtc] < {2} THEN {2} ELSE [LastViewedUtc] END
                WHERE [{{tables.ItemColumn}}] = {0};
                IF @@ROWCOUNT = 0
                    INSERT INTO [{{tables.Totals}}] ([{{tables.ItemColumn}}], [WorkspaceId], [Views], [LastViewedUtc]) VALUES ({0}, {1}, 1, {2});
            END
            """,
            viewed.ItemId,
            workspaceId,
            viewedUtc,
            viewed.VisitorHash,
            named,
            (byte)viewed.Source,
            day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            day,
            viewed.Mode is { } shown ? (byte)shown : null,
            delivered.MessageId,
            viewedUtc - ViewRecorder.RepeatWindow,
            viewedUtc + ViewRecorder.RepeatWindow);
        await db.InTransactionAsync(ct => db.Database.ExecuteSqlAsync(sql, ct), cancellationToken);
    }
}
