using Nabu.Core.Guides;

namespace Nabu.Core.Library;

/// <summary>LIB-09: what a bulk action does to each guide. Stored as numbers: never renumber.</summary>
public enum BulkActionKind
{
    /// <summary>Moves each guide into one folder (LIB-03).</summary>
    Move = 0,

    /// <summary>Adds one tag to each guide, keeping its other tags (LIB-04).</summary>
    Tag = 1,

    /// <summary>Moves each guide to the trash (LIB-08).</summary>
    Delete = 2,

    /// <summary>Shares each guide with one person, with View or Edit (SHR-01).</summary>
    Share = 3,

    /// <summary>Stops sharing each guide with one person (SHR-01).</summary>
    Unshare = 4,

    /// <summary>Exports every guide into one zip (EXP-01, EXP-02, EXP-09).</summary>
    Export = 5,

    /// <summary>
    /// Gives one person or one team View, Comment, Edit or Manage on each guide, page and folder, or changes the level
    /// they were given there (USR-05, USR-06). Each item needs Manage.
    /// </summary>
    GiveAccess = 6,

    /// <summary>Takes away the access given to one person or one team on each guide, page and folder. Each item needs Manage.</summary>
    RemoveAccess = 7,
}

/// <summary>LIB-09: where a bulk action is. Stored as numbers: never renumber.</summary>
public enum BulkActionStatus
{
    Queued = 0,
    Running = 1,

    /// <summary>Every guide was done or skipped; the report says which.</summary>
    Completed = 2,

    /// <summary>It stopped before the end (<see cref="BulkAction.FailureReason"/>); guides it reached keep what was done to them.</summary>
    Failed = 3,
}

/// <summary>LIB-09: what happened to one guide of a bulk action. Stored as numbers: never renumber.</summary>
public enum BulkItemOutcome
{
    Pending = 0,
    Done = 1,
    Skipped = 2,
}

/// <summary>
/// LIB-09 (ADR 0032): one action on many guides, asked for by one person, who alone can see it. A job works through its
/// <see cref="BulkActionItem"/>s in order, a batch per run. <see cref="Position"/> is the cursor, saved with every
/// guide's outcome, so the work resumes where it stopped. Each guide's permission is checked when the job reaches it,
/// never when the action was asked for.
/// </summary>
public sealed class BulkAction
{
    /// <summary>The most guides, pages and folders one bulk action takes.</summary>
    public const int MaxGuides = 500;

    public const int FailureReasonMaxLength = 300;

    public const int FileNameMaxLength = ExportFile.FileNameMaxLength;

    /// <summary>A finished bulk action, its report and its zip are kept this long, as exports are.</summary>
    public static readonly TimeSpan Lifetime = ExportFile.Lifetime;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public Guid RequestedByUserId { get; set; }

    public BulkActionKind Action { get; set; }

    public BulkActionStatus Status { get; set; } = BulkActionStatus.Queued;

    /// <summary>Move: the folder the guides go into.</summary>
    public Guid? FolderId { get; set; }

    /// <summary>Tag: the tag's name, cleaned (it is made if need be).</summary>
    public string? TagName { get; set; }

    /// <summary>Share and Unshare, GiveAccess and RemoveAccess: the person.</summary>
    public Guid? TargetUserId { get; set; }

    /// <summary>GiveAccess and RemoveAccess: the team, instead of a person.</summary>
    public Guid? TargetTeamId { get; set; }

    /// <summary>Share: View or Edit.</summary>
    public SharePermission? Permission { get; set; }

    /// <summary>GiveAccess: View, Comment, Edit or Manage.</summary>
    public Permissions.AccessLevel? Level { get; set; }

    /// <summary>Export: the format of each guide in the zip.</summary>
    public ExportFormat? Format { get; set; }

    /// <summary>How many guides the action was asked for (each at most once).</summary>
    public int Total { get; set; }

    /// <summary>The cursor: every guide before this position has been done or skipped.</summary>
    public int Position { get; set; }

    /// <summary>
    /// Where the current batch started. Only the job queued with this cursor may work on the action, so a run that is
    /// repeated after a crash never works alongside the run that followed it.
    /// </summary>
    public int BatchStart { get; set; }

    public int Done { get; set; }

    public int Skipped { get; set; }

    /// <summary>Why it failed, in English; translated when shown (L10N-01).</summary>
    public string? FailureReason { get; set; }

    /// <summary>Export: the zip, once it is made.</summary>
    public string? BlobKey { get; set; }

    public string? FileName { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime? StartedUtc { get; set; }

    /// <summary>When the job last saved progress. An action without progress for long is failed by the clean-up.</summary>
    public DateTime UpdatedUtc { get; set; }

    public DateTime? CompletedUtc { get; set; }

    /// <summary>When the action, its report and its zip are deleted: a day after it finished.</summary>
    public DateTime? ExpiresUtc { get; set; }

    public bool IsFinished => Status is BulkActionStatus.Completed or BulkActionStatus.Failed;
}

/// <summary>
/// LIB-09: one guide (or, ADR 0074, one page; or, for a change of access, one folder) of a bulk action, in the order it
/// was asked for, and what happened to it.
/// </summary>
public sealed class BulkActionItem
{
    public const int ReasonMaxLength = 500;

    public const int PartNameMaxLength = 120;

    public Guid BulkActionId { get; set; }

    public int Position { get; set; }

    /// <summary>ADR 0074: whether <see cref="GuideId"/> is a guide, a page or a folder.</summary>
    public Permissions.ItemType ItemType { get; set; } = Permissions.ItemType.Guide;

    /// <summary>The guide, or the page or folder when <see cref="ItemType"/> says so.</summary>
    public Guid GuideId { get; set; }

    public BulkItemOutcome Outcome { get; set; }

    /// <summary>
    /// Why the guide was skipped: the refusal of the command, written in the requester's language when the guide was
    /// processed (the commands answer with finished sentences, some naming a person). Null when the guide was not found
    /// for the requester: the report then says "not found", in the language of whoever reads it.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>Export: the guide's own export file, until it is packed into the zip.</summary>
    public string? PartBlobKey { get; set; }

    /// <summary>Export: the guide's name in the zip, from its title when it was exported (without an extension).</summary>
    public string? PartName { get; set; }

    /// <summary>
    /// Export of a page (WP-1.1, SEC-15): the guides whose steps went into its part (<see cref="ExportFile.JoinGuideIds"/>).
    /// The zip is served only while the requester can still read every one of them.
    /// </summary>
    public string? EmbeddedGuideIds { get; set; }
}
