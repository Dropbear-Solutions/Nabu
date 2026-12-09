using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;

namespace Nabu.Infrastructure.Audit;

/// <summary>
/// ADM-04: writes audited events (<see cref="IAuditedEvent"/>) to the audit log. It is the only writer, and it only
/// ever inserts. Both writes are idempotent, so an event delivered again after a failure is recorded once. With the
/// audit log switched off (<see cref="AuditOptions.Enabled"/>, testing only) it writes nothing.
/// </summary>
internal sealed class AuditSubscriber(AuditDbContext audit, NabuDbContext db, IOptions<AuditOptions> options, TimeProvider time) : IOutboxSubscriber
{
    public async Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        if (!options.Value.Enabled || delivered.Event is not IAuditedEvent audited)
        {
            return;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var target = audited.AuditTarget;
        var name = target.Name is { Length: > AuditPersonalData.TargetNameMaxLength } tooLong ? tooLong[..AuditPersonalData.TargetNameMaxLength] : target.Name;
        if (delivered.ClientIp is not null || delivered.UserAgent is not null || name is not null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO [AuditPersonalData] ([OutboxMessageId], [ClientIp], [UserAgent], [TargetName], [RecordedUtc])
                SELECT {delivered.MessageId}, {delivered.ClientIp}, {delivered.UserAgent}, {name}, {now}
                WHERE NOT EXISTS (SELECT 1 FROM [AuditPersonalData] WHERE [OutboxMessageId] = {delivered.MessageId})
                """,
                cancellationToken);
        }

        var details = audited.AuditDetails.Count == 0 ? null : JsonSerializer.Serialize(audited.AuditDetails, DomainEventRegistry.Json);
        try
        {
            await audit.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO [AuditEntries] ([OutboxMessageId], [OccurredUtc], [Action], [WorkspaceId], [ActorUserId], [TargetType], [TargetId], [DetailsJson], [RecordedUtc])
                SELECT {delivered.MessageId}, {delivered.OccurredUtc}, {delivered.Type}, {delivered.WorkspaceId}, {delivered.ActorUserId}, {target.Type}, {target.Id}, {details}, {now}
                WHERE NOT EXISTS (SELECT 1 FROM [AuditEntries] WHERE [OutboxMessageId] = {delivered.MessageId})
                """,
                cancellationToken);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            // Delivered twice at the same moment: the other delivery wrote the entry.
        }
    }
}
