using Nabu.Core.Permissions;

namespace Nabu.Core.Notifications;

/// <summary>
/// COL-06 (ADR 0041): something a person is told about, in the bell and, as they choose for its type, by email at once
/// or in a daily digest. Made from a domain event by the notifications subscriber (ADR 0022); the event's outbox ID
/// makes a repeated delivery harmless.
/// </summary>
public sealed class Notification
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>Who is told.</summary>
    public Guid UserId { get; set; }

    public Guid? WorkspaceId { get; set; }

    /// <summary>One of <see cref="NotificationTypes"/>.</summary>
    public string Type { get; set; } = string.Empty;

    public ItemType? ItemType { get; set; }

    public Guid? ItemId { get; set; }

    public Guid? CommentId { get; set; }

    /// <summary>Who did it, shown with the notification.</summary>
    public Guid? ActorUserId { get; set; }

    /// <summary>The outbox message it was made from.</summary>
    public Guid SourceEventId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime? ReadUtc { get; set; }

    /// <summary>
    /// When email dealt with it: it was emailed on its own or in a digest, or left out of the email because the person
    /// could no longer open its item by then. Null while it has not been, and for good while its type is set to "Never".
    /// </summary>
    public DateTime? EmailedUtc { get; set; }
}

/// <summary>COL-06: how a person wants to be emailed about one type of notification. No row means the type's default.</summary>
public sealed class NotificationPreference
{
    public Guid UserId { get; set; }

    public string Type { get; set; } = string.Empty;

    public NotificationEmail Email { get; set; }
}

/// <summary>COL-06: when a notification is emailed. Stored as numbers: never renumber.</summary>
public enum NotificationEmail
{
    Immediately = 0,
    DailyDigest = 1,
    Never = 2,
}

/// <summary>COL-06 (ADR 0041): the kinds of notification, their stable names (stored) and their default email choice.</summary>
public static class NotificationTypes
{
    /// <summary>COL-02: someone mentioned you in a comment.</summary>
    public const string Mention = "comment.mention";

    /// <summary>COL-01: someone replied in a thread you started or replied to.</summary>
    public const string Reply = "comment.reply";

    /// <summary>COL-01: someone commented on a guide you own.</summary>
    public const string CommentOnYourItem = "comment.on_your_item";

    /// <summary>USR-06: you were given access to a folder or a guide.</summary>
    public const string AccessGranted = "access.granted";

    /// <summary>COL-05: a guide was transferred to you.</summary>
    public const string OwnershipTransferred = "item.ownership_transferred";

    /// <summary>COL-04: someone asked you to review a guide.</summary>
    public const string ReviewRequested = "review.requested";

    /// <summary>COL-04: a reviewer approved a guide you sent for review.</summary>
    public const string ReviewApproved = "review.approved";

    /// <summary>COL-04: a reviewer asked for changes to a guide you sent for review.</summary>
    public const string ChangesRequested = "review.changes_requested";

    public static IReadOnlyList<string> All { get; } = [Mention, Reply, CommentOnYourItem, AccessGranted, OwnershipTransferred, ReviewRequested, ReviewApproved, ChangesRequested];

    /// <summary>What a type is emailed as until the person chooses.</summary>
    public static NotificationEmail DefaultEmail(string type) => type switch
    {
        Mention or OwnershipTransferred or ReviewRequested or ReviewApproved or ChangesRequested => NotificationEmail.Immediately,
        _ => NotificationEmail.DailyDigest,
    };

    /// <summary>Whether a type is about a review, so its link opens the guide's review in the editor.</summary>
    public static bool IsAboutReview(string type) => type is ReviewRequested or ReviewApproved or ChangesRequested;
}
