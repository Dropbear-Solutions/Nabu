namespace Nabu.Core.Events;

/// <summary>
/// COL-01 (ADR 0040): a comment was added to an item or one of its steps, starting a thread (<see cref="ThreadId"/> null)
/// or replying in one. <see cref="MentionedUserIds"/> are the people it mentions who can see the item, the ones
/// notified (COL-02); a mention never gives access. The text is not in the event: subscribers read the comment.
/// </summary>
[EventName("comment.added")]
public sealed record CommentAdded(Guid CommentId, string ItemType, Guid ItemId, Guid? StepId, Guid? ThreadId, Guid AuthorId, IReadOnlyList<Guid> MentionedUserIds) : DomainEvent;

/// <summary>COL-01: its author changed a comment; <see cref="NewlyMentionedUserIds"/> are notified as for a new one.</summary>
[EventName("comment.edited")]
public sealed record CommentEdited(Guid CommentId, string ItemType, Guid ItemId, IReadOnlyList<Guid> NewlyMentionedUserIds) : DomainEvent;

/// <summary>COL-01: a comment was deleted, by its author or, on their item, by someone who manages it (audited).</summary>
[EventName("comment.deleted")]
public sealed record CommentDeleted(Guid CommentId, string ItemType, Guid ItemId, string ItemName, Guid AuthorId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new(ItemType, ItemId, ItemName);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["commentId"] = CommentId.ToString(),
        ["authorId"] = AuthorId.ToString(),
    };
}

/// <summary>COL-03: a thread was resolved.</summary>
[EventName("comment.resolved")]
public sealed record CommentThreadResolved(Guid ThreadId, string ItemType, Guid ItemId) : DomainEvent;

/// <summary>COL-03: a resolved thread was reopened.</summary>
[EventName("comment.reopened")]
public sealed record CommentThreadReopened(Guid ThreadId, string ItemType, Guid ItemId) : DomainEvent;

/// <summary>
/// COL-05 (ADR 0041): an item's owner changed, by its owner or a workspace owner or admin. Audited, and the new owner is
/// notified.
/// </summary>
[EventName("item.ownership_transferred")]
public sealed record OwnershipTransferred(string ItemType, Guid ItemId, string ItemName, Guid PreviousOwnerId, Guid NewOwnerId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new(ItemType, ItemId, ItemName);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["previousOwnerId"] = PreviousOwnerId.ToString(),
        ["newOwnerId"] = NewOwnerId.ToString(),
    };
}
