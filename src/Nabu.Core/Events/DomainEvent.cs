namespace Nabu.Core.Events;

/// <summary>
/// Something that happened in Nabu, raised by the code that made it happen (ADR 0022). Events are written to the
/// outbox in the same transaction as the change, then delivered to the audit log (ADM-04), notifications (COL-06),
/// webhooks (EXT-03) and analytics (ANL). Nothing writes to those four directly.
/// </summary>
public abstract record DomainEvent
{
    /// <summary>The workspace the event belongs to, if any (sign-ins, for example, belong to none).</summary>
    public Guid? WorkspaceId { get; init; }

    /// <summary>Who caused it. Left empty, it is the signed-in person of the current request, if any.</summary>
    public Guid? ActorUserId { get; init; }
}

/// <summary>
/// The stable name of an event type, such as <c>guide.deleted</c>. It is stored in the outbox and the audit log and
/// will be the webhook event name (EXT-03), so it is never renamed once released.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class EventNameAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>What an audited event was done to.</summary>
/// <param name="Type">Guide, User, Workspace, Invitation, ShareLink, Export and so on.</param>
/// <param name="Id">The target's ID.</param>
/// <param name="Name">
/// A readable name at the time (a guide's title, a person's email). Personal data: kept outside the audit database,
/// so GDPR erasure can clear it (ADR 0023).
/// </param>
public sealed record AuditTarget(string Type, Guid? Id, string? Name = null);

/// <summary>
/// ADM-04: an event that belongs in the audit log (sign-ins, sharing, links, exports, deletions, restores, permission,
/// role and settings changes, API tokens). Other events (a step's text changing) are not audited.
/// </summary>
public interface IAuditedEvent
{
    AuditTarget AuditTarget { get; }

    /// <summary>Details worth keeping, with no personal data (roles, access levels, formats, field names).</summary>
    IReadOnlyDictionary<string, string> AuditDetails => EmptyDetails;

    private static readonly IReadOnlyDictionary<string, string> EmptyDetails = new Dictionary<string, string>();
}

/// <summary>
/// ANL-06 (ADR 0080): an event that tells no more about who caused it than it holds itself. Its outbox row keeps no
/// actor, client address or browser, so a reading counted without names leaves no personal data behind.
/// </summary>
public interface IAnonymousEvent;

/// <summary>Raises domain events. Implemented by the outbox (ADR 0022).</summary>
public interface IDomainEvents
{
    /// <summary>
    /// Stages <paramref name="domainEvent"/> in the current unit of work: it is written by the caller's next
    /// <c>SaveChanges</c>, in the same transaction as the change it describes, or not at all. Raising the same event
    /// again before it is saved (a retried transaction) stages it once.
    /// </summary>
    void Raise(DomainEvent domainEvent);

    /// <summary>Writes <paramref name="domainEvent"/> at once, on its own (for events that change no data, such as a sign-in).</summary>
    Task PublishAsync(DomainEvent domainEvent, CancellationToken cancellationToken);
}
