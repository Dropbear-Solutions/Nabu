namespace Nabu.Core.Events;

/// <summary>
/// SEC-20 (ADR 0091): a honey trap was triggered. <see cref="Trap"/> is its kind and <see cref="Blocked"/> what was
/// blocked: <c>user</c>, <c>address</c>, <c>user+address</c> or <c>nothing</c>. The visitor's address and browser are the
/// entry's personal data, as for every request (ADR 0023). Audited; with nobody signed in it belongs to no workspace, so
/// the Owners of the server's workspace read it, as they do the failed sign-ins that match no account (ADR 0084).
/// </summary>
[EventName("honey_trap.triggered")]
public sealed record HoneyTrapTriggered(Guid? UserId, string Trap, string Blocked) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["trap"] = Trap, ["blocked"] = Blocked };
}

/// <summary>SEC-20: an account blocked by a honey trap was let back in, by an Owner of the server's workspace or the operator (no actor).</summary>
[EventName("honey_trap.user_unblocked")]
public sealed record HoneyTrapUserUnblocked(Guid UserId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);
}

/// <summary>
/// SEC-20: an IP address blocked by a honey trap was let back in. The address is the entry's personal data (the target's
/// name), so it is not in the audit database.
/// </summary>
[EventName("honey_trap.address_unblocked")]
public sealed record HoneyTrapAddressUnblocked(string Address) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Address", null, Address);
}
