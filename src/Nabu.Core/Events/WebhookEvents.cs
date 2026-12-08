namespace Nabu.Core.Events;

/// <summary>
/// EXT-03 (ADR 0065): a webhook was made. Its address can hold a secret of the receiver's, so only its host is recorded.
/// </summary>
[EventName("webhook.created")]
public sealed record WebhookCreated(Guid WebhookId, string Name, string Host, IReadOnlyList<string> Events) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Webhook", WebhookId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["host"] = Host, ["events"] = string.Join(' ', Events) };
}

/// <summary>
/// A webhook was changed. <see cref="Changes"/> holds what changed, as text: <c>name</c>, <c>host</c> (also when only
/// the rest of the address changed), <c>events</c> and <c>enabled</c>.
/// </summary>
[EventName("webhook.changed")]
public sealed record WebhookChanged(Guid WebhookId, string Name, IReadOnlyDictionary<string, string> Changes) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Webhook", WebhookId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => Changes;
}

/// <summary>A webhook was deleted, with its log.</summary>
[EventName("webhook.deleted")]
public sealed record WebhookDeleted(Guid WebhookId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Webhook", WebhookId, Name);
}

/// <summary>A webhook was given a new signing key; the old one signs too for a day.</summary>
[EventName("webhook.secret_rotated")]
public sealed record WebhookSecretRotated(Guid WebhookId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Webhook", WebhookId, Name);
}
