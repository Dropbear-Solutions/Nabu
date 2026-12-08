using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Events;

/// <summary>An event as the outbox delivers it to a subscriber.</summary>
public sealed record DeliveredEvent(
    Guid MessageId,
    string Type,
    DomainEvent Event,
    DateTime OccurredUtc,
    Guid? WorkspaceId,
    Guid? ActorUserId,
    string? ClientIp,
    string? UserAgent);

/// <summary>
/// ADR 0022: receives every domain event once it is committed: the audit log (ADM-04), and later notifications
/// (COL-06), webhooks (EXT-03) and analytics (ANL). A delivery can be repeated after a failure, so a subscriber must
/// be idempotent (keyed by <see cref="DeliveredEvent.MessageId"/>).
/// </summary>
public interface IOutboxSubscriber
{
    Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken);
}

/// <summary>Delivers one outbox message to every subscriber. Queued in the same transaction as the message.</summary>
public sealed record DispatchOutboxMessage(Guid MessageId) : IJobPayload
{
    public static string JobType => "outbox.dispatch";

    /// <summary>The audit log must not miss an event: about four hours of retries before an administrator has to look.</summary>
    public static int MaxAttempts => 10;
}

internal sealed class DispatchOutboxMessageHandler(
    NabuDbContext db,
    IEnumerable<IOutboxSubscriber> subscribers,
    DomainEventRegistry registry,
    TimeProvider time,
    ILogger<DispatchOutboxMessageHandler> logger) : IJobHandler<DispatchOutboxMessage>
{
    public async Task HandleAsync(DispatchOutboxMessage payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var message = await db.OutboxMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == payload.MessageId, cancellationToken);
        if (message is null || message.DispatchedUtc is not null)
        {
            return;
        }

        var delivered = new DeliveredEvent(
            message.Id,
            message.Type,
            registry.Deserialize(message.Type, message.PayloadJson),
            message.OccurredUtc,
            message.WorkspaceId,
            message.ActorUserId,
            message.ClientIp,
            message.UserAgent);
        foreach (var subscriber in subscribers)
        {
            await subscriber.HandleAsync(delivered, cancellationToken);
        }

        await db.OutboxMessages.Where(m => m.Id == message.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.DispatchedUtc, time.GetUtcNow().UtcDateTime), cancellationToken);
        logger.LogDebug("Event {MessageId} ({Type}) delivered.", message.Id, message.Type);
    }
}

/// <summary>Deletes delivered events after <see cref="OutboxOptions.RetentionDays"/>: they hold client addresses.</summary>
internal sealed class OutboxCleanupTask(NabuDbContext db, IOptions<OutboxOptions> options, TimeProvider time) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow().UtcDateTime.AddDays(-options.Value.RetentionDays);
        while (await db.OutboxMessages.Where(m => m.DispatchedUtc != null && m.DispatchedUtc < cutoff).Take(1000).ExecuteDeleteAsync(cancellationToken) == 1000)
        {
        }
    }
}
