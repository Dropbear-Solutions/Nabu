namespace Nabu.Core.Events;

/// <summary>USR-05: a team was made.</summary>
[EventName("team.created")]
public sealed record TeamCreated(Guid TeamId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Team", TeamId, Name);
}

/// <summary>USR-05: a team was renamed.</summary>
[EventName("team.renamed")]
public sealed record TeamRenamed(Guid TeamId, string Name, string PreviousName) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Team", TeamId, Name);
}

/// <summary>USR-05: a team was deleted, with the access it had been given.</summary>
[EventName("team.deleted")]
public sealed record TeamDeleted(Guid TeamId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Team", TeamId, Name);
}

/// <summary>USR-05: someone joined a team, and with it whatever the team has access to.</summary>
[EventName("team.member_added")]
public sealed record TeamMemberAdded(Guid TeamId, string Name, Guid UserId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Team", TeamId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["userId"] = UserId.ToString() };
}

/// <summary>USR-05: someone left a team.</summary>
[EventName("team.member_removed")]
public sealed record TeamMemberRemoved(Guid TeamId, string Name, Guid UserId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Team", TeamId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["userId"] = UserId.ToString() };
}

/// <summary>
/// USR-06: a person or a team was given access to a folder or a guide, or their level changed. <see cref="ItemType"/>
/// is <c>Folder</c> or <c>Guide</c>, <see cref="PrincipalType"/> <c>User</c> or <c>Team</c>, the levels View, Comment,
/// Edit or Manage (<see cref="PreviousLevel"/> null for new access).
/// </summary>
[EventName("access.granted")]
public sealed record AccessGranted(string ItemType, Guid ItemId, string ItemName, string PrincipalType, Guid PrincipalId, string Level, string? PreviousLevel) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new(ItemType, ItemId, ItemName);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["principalType"] = PrincipalType,
        ["principalId"] = PrincipalId.ToString(),
        ["level"] = Level,
        ["previousLevel"] = PreviousLevel ?? "none",
    };
}

/// <summary>USR-06: a person or a team no longer has access given on a folder or a guide.</summary>
[EventName("access.removed")]
public sealed record AccessRemoved(string ItemType, Guid ItemId, string ItemName, string PrincipalType, Guid PrincipalId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new(ItemType, ItemId, ItemName);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["principalType"] = PrincipalType,
        ["principalId"] = PrincipalId.ToString(),
    };
}
