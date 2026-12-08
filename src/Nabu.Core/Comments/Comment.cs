using Nabu.Core.Permissions;

namespace Nabu.Core.Comments;

/// <summary>
/// COL-01 and COL-03 (ADR 0040): a comment on an item (a guide now, a page in v1.0), or on one of its steps. A comment
/// with no <see cref="ThreadId"/> starts a thread; replies carry the ID of the comment that started it, so threads are
/// one level deep. Only a thread can be resolved and reopened. Deleting a comment that has replies keeps it as "deleted"
/// so the thread still reads; the item's purge removes every comment on it.
/// </summary>
public sealed class Comment
{
    /// <summary>The longest text a comment can have, in characters of its Markdown-lite source.</summary>
    public const int BodyMaxLength = 5000;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public ItemType ItemType { get; set; }

    public Guid ItemId { get; set; }

    /// <summary>The step it is about, or null for the item as a whole. A step removed later leaves the comment in place.</summary>
    public Guid? StepId { get; set; }

    /// <summary>The comment that started the thread, for a reply; null for a comment that starts one.</summary>
    public Guid? ThreadId { get; set; }

    public Guid AuthorId { get; set; }

    /// <summary>Markdown-lite source; a mention is written <c>@[Name](user:{id})</c>. Empty once deleted.</summary>
    public string Body { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    public DateTime? EditedUtc { get; set; }

    public DateTime? DeletedUtc { get; set; }

    public Guid? DeletedById { get; set; }

    /// <summary>When the thread was resolved (threads only); null while it is open.</summary>
    public DateTime? ResolvedUtc { get; set; }

    public Guid? ResolvedById { get; set; }
}

/// <summary>COL-02 (ADR 0040): a person mentioned in a comment, so an edit notifies only people it newly mentions.</summary>
public sealed class CommentMention
{
    public Guid CommentId { get; set; }

    public Guid UserId { get; set; }
}
