using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Events;

/// <summary>
/// ADR 0022: raises domain events into the outbox. <see cref="Raise"/> stages the event and its delivery job in the
/// request's <see cref="NabuDbContext"/>, so they are written in the caller's transaction or not at all.
/// </summary>
internal sealed class OutboxDomainEvents(
    NabuDbContext db,
    IJobQueue jobs,
    IRequestInfo request,
    DomainEventRegistry registry,
    IServiceScopeFactory scopes,
    TimeProvider time) : IDomainEvents
{
    public void Raise(DomainEvent domainEvent)
    {
        var message = ToMessage(domainEvent);

        // A transaction retried by the execution strategy raises the same events again while the first copies are
        // still staged (SaveChanges with acceptAllChangesOnSuccess: false keeps them). Stage each event once.
        if (db.ChangeTracker.Entries<OutboxMessage>().Any(e => e.State == EntityState.Added && e.Entity.Type == message.Type && e.Entity.PayloadJson == message.PayloadJson))
        {
            return;
        }

        db.OutboxMessages.Add(message);
        jobs.Enqueue(new DispatchOutboxMessage(message.Id), workspaceId: message.WorkspaceId);
    }

    public async Task PublishAsync(DomainEvent domainEvent, CancellationToken cancellationToken)
    {
        var message = ToMessage(domainEvent);
        await using var scope = scopes.CreateAsyncScope();
        var own = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        own.OutboxMessages.Add(message);
        scope.ServiceProvider.GetRequiredService<IJobQueue>().Enqueue(new DispatchOutboxMessage(message.Id), workspaceId: message.WorkspaceId);
        await own.SaveChangesAsync(cancellationToken);
    }

    private OutboxMessage ToMessage(DomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (domainEvent is IAnonymousEvent)
        {
            // ANL-06 (ADR 0080): nothing about the request goes with it; the event says all it may.
            return new OutboxMessage
            {
                Type = registry.NameOf(domainEvent),
                PayloadJson = DomainEventRegistry.Serialize(domainEvent with { ActorUserId = null }),
                OccurredUtc = time.GetUtcNow().UtcDateTime,
                WorkspaceId = domainEvent.WorkspaceId,
            };
        }

        if (domainEvent.ActorUserId is null && request.UserId is { } userId)
        {
            domainEvent = domainEvent with { ActorUserId = userId };
        }

        var userAgent = request.UserAgent;
        return new OutboxMessage
        {
            Type = registry.NameOf(domainEvent),
            PayloadJson = DomainEventRegistry.Serialize(domainEvent),
            OccurredUtc = time.GetUtcNow().UtcDateTime,
            WorkspaceId = domainEvent.WorkspaceId,
            ActorUserId = domainEvent.ActorUserId,
            ClientIp = request.ClientIp,
            UserAgent = userAgent is { Length: > OutboxMessage.UserAgentMaxLength } ? userAgent[..OutboxMessage.UserAgentMaxLength] : userAgent,
        };
    }
}
