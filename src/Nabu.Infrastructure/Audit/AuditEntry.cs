namespace Nabu.Infrastructure.Audit;

/// <summary>
/// ADM-04: one entry of the audit log, in its own database that the application can append to and read but never
/// change (ADR 0023). It holds IDs and non-personal details only; names, addresses and browsers are in
/// <see cref="AuditPersonalData"/> in the main database, so GDPR erasure (ADM-09) never needs to touch this row.
/// </summary>
public sealed class AuditEntry
{
    public const int ActionMaxLength = 100;
    public const int TargetTypeMaxLength = 50;
    public const int DetailsMaxLength = 4000;
    public const string AppendOnlyTrigger = "TR_AuditEntries_AppendOnly";

    public long Id { get; set; }

    /// <summary>The outbox message the entry came from: unique, so a repeated delivery is written once.</summary>
    public Guid OutboxMessageId { get; set; }

    public DateTime OccurredUtc { get; set; }

    /// <summary>The event's name (ADR 0022), such as <c>guide.deleted</c> or <c>user.sign_in_failed</c>.</summary>
    public string Action { get; set; } = string.Empty;

    public Guid? WorkspaceId { get; set; }

    public Guid? ActorUserId { get; set; }

    public string TargetType { get; set; } = string.Empty;

    public Guid? TargetId { get; set; }

    /// <summary>Non-personal details as a JSON object (roles, access levels, formats).</summary>
    public string? DetailsJson { get; set; }

    public DateTime RecordedUtc { get; set; }
}

/// <summary>
/// ADR 0023: the personal data that goes with an audit entry (client address, browser, the target's name), kept in
/// the main database where GDPR erasure (ADM-09) can clear it. Keyed by the entry's outbox message ID.
/// </summary>
public sealed class AuditPersonalData
{
    public const int TargetNameMaxLength = 256;

    public Guid OutboxMessageId { get; set; }

    public string? ClientIp { get; set; }

    public string? UserAgent { get; set; }

    public string? TargetName { get; set; }

    public DateTime RecordedUtc { get; set; }
}
