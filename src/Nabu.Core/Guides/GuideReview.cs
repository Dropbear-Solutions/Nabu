namespace Nabu.Core.Guides;

/// <summary>COL-04 (ADR 0058): where a review stands. Stored as numbers: never renumber.</summary>
public enum GuideReviewState
{
    /// <summary>Waiting for its reviewers.</summary>
    Open = 0,

    /// <summary>Approved by as many reviewers as it needed: its version was published.</summary>
    Approved = 1,

    /// <summary>A reviewer asked for changes, which closes it.</summary>
    ChangesRequested = 2,

    /// <summary>Someone who edits the guide took it back.</summary>
    Withdrawn = 3,

    /// <summary>A newer version of the guide was sent for review.</summary>
    Superseded = 4,
}

/// <summary>COL-04: what a reviewer decided. Stored as numbers: never renumber.</summary>
public enum ReviewDecision
{
    Approved = 0,
    ChangesRequested = 1,
}

/// <summary>
/// COL-04 (ADR 0058): a request that named people review one version of an item before readers get it. The approvals
/// are for that version, whatever happens to the item meanwhile; the last one it needs publishes it. ADR 0074: guides
/// and pages are reviewed alike, each kind in its own table with a key to its items (<see cref="GuideReview"/>,
/// <see cref="Pages.PageReview"/>).
/// </summary>
public abstract class ItemReview
{
    public const int MessageMaxLength = 1000;

    /// <summary>How many people one review may name.</summary>
    public const int MaxReviewers = 20;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>The guide or page under review.</summary>
    public Guid ItemId { get; set; }

    /// <summary>The version under review (<see cref="GuideVersionKind.Review"/>).</summary>
    public int VersionNumber { get; set; }

    public Guid? RequestedById { get; set; }

    public DateTime RequestedUtc { get; set; }

    /// <summary>How many approvals publish it: what the folder required when it was sent.</summary>
    public int RequiredApprovals { get; set; }

    /// <summary>A note for the reviewers, as plain text.</summary>
    public string? Message { get; set; }

    public GuideReviewState State { get; set; }

    public DateTime? ClosedUtc { get; set; }

    /// <summary>Who closed it: the last approver, the reviewer who asked for changes, or who withdrew or replaced it.</summary>
    public Guid? ClosedById { get; set; }
}

/// <summary>COL-04: a person asked to review, and what they decided (null while they have not).</summary>
public abstract class ItemReviewer
{
    public const int CommentMaxLength = 2000;

    public Guid ReviewId { get; set; }

    public Guid UserId { get; set; }

    public ReviewDecision? Decision { get; set; }

    public DateTime? DecidedUtc { get; set; }

    /// <summary>What they wrote with their decision, as plain text.</summary>
    public string? Comment { get; set; }
}

/// <summary>COL-04 (ADR 0058): a review of a guide (<see cref="ItemReview.ItemId"/> is stored as <c>GuideId</c>).</summary>
public sealed class GuideReview : ItemReview;

/// <summary>COL-04: a reviewer of a guide.</summary>
public sealed class GuideReviewer : ItemReviewer;
