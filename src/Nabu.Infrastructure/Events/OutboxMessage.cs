namespace Nabu.Infrastructure.Events;

/// <summary>
/// ADR 0022: a domain event, written in the same transaction as the change it describes and delivered afterwards by
/// <see cref="DispatchOutboxMessage"/>. Kept for <see cref="OutboxOptions.RetentionDays"/> after delivery.
/// </summary>
public sealed class OutboxMessage
{
    public const int TypeMaxLength = 100;
    public const int ClientIpMaxLength = 45;
    public const int UserAgentMaxLength = 512;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>The event's stable name (<see cref="Core.Events.EventNameAttribute"/>), such as <c>guide.deleted</c>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>The event as JSON.</summary>
    public string PayloadJson { get; set; } = "{}";

    public DateTime OccurredUtc { get; set; }

    public Guid? WorkspaceId { get; set; }

    public Guid? ActorUserId { get; set; }

    /// <summary>The client address of the request that raised the event, if any. Personal data (ADR 0023).</summary>
    public string? ClientIp { get; set; }

    /// <summary>The browser's User-Agent of that request, cut to <see cref="UserAgentMaxLength"/>. Personal data.</summary>
    public string? UserAgent { get; set; }

    /// <summary>When every subscriber had the event.</summary>
    public DateTime? DispatchedUtc { get; set; }
}

/// <summary>The <c>Outbox</c> settings.</summary>
public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    /// <summary>Days a delivered event is kept in the outbox (it holds client addresses, so not for long).</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>
    /// NFR-08: an event still undelivered this long after it happened, and this long after its delivery last failed for
    /// good, is delivered again (<see cref="OutboxRedeliveryTask"/>). Longer than the ten tries of a delivery take.
    /// </summary>
    public TimeSpan RedeliverAfter { get; set; } = TimeSpan.FromHours(6);
}
