namespace Nabu.Core.Events;

/// <summary>
/// SEC-08 (ADR 0037): someone made a personal access token. <see cref="Scopes"/> are separated by spaces;
/// <see cref="Expires"/> is the day it stops working (yyyy-MM-dd). The event's workspace is the one the token is limited
/// to, if any. Never contains the token, or any part of it.
/// </summary>
[EventName("token.created")]
public sealed record TokenCreated(Guid TokenId, string Name, string Scopes, string Expires) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ApiToken", TokenId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["scopes"] = Scopes, ["expires"] = Expires };
}

/// <summary>SEC-08 (ADR 0037): a personal access token was revoked by its person.</summary>
[EventName("token.revoked")]
public sealed record TokenRevoked(Guid TokenId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ApiToken", TokenId, Name);
}

/// <summary>
/// SEC-08 (ADR 0037): an owner or admin made a workspace API key, with its own service account
/// (<see cref="ServiceAccountId"/>) as a member of the workspace with <see cref="Role"/>. <see cref="Expires"/> is the
/// day it stops working (yyyy-MM-dd) or <c>never</c>. Never contains the key, or any part of it.
/// </summary>
[EventName("api_key.created")]
public sealed record ApiKeyCreated(Guid KeyId, string Name, Guid ServiceAccountId, string Role, string Scopes, string Expires) : DomainEvent, IAuditedEvent
{
    public const string NeverExpires = "never";

    public AuditTarget AuditTarget => new("ApiKey", KeyId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["serviceAccountId"] = ServiceAccountId.ToString(),
        ["role"] = Role,
        ["scopes"] = Scopes,
        ["expires"] = Expires,
    };
}

/// <summary>SEC-08 (ADR 0037): a workspace API key was revoked; its service account and access stay until it is deleted.</summary>
[EventName("api_key.revoked")]
public sealed record ApiKeyRevoked(Guid KeyId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ApiKey", KeyId, Name);
}

/// <summary>
/// SEC-08 (ADR 0037): a workspace API key was deleted, with its service account's membership and the access it had been
/// given. What the key made stays, owned by its service account.
/// </summary>
[EventName("api_key.deleted")]
public sealed record ApiKeyDeleted(Guid KeyId, string Name, Guid ServiceAccountId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ApiKey", KeyId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["serviceAccountId"] = ServiceAccountId.ToString() };
}
