namespace Nabu.Core.Events;

/// <summary>LIB-08 (ADR 0031): why something left the trash for good.</summary>
public static class PurgeReasons
{
    /// <summary>Its time in the trash ended (the workspace's retention).</summary>
    public const string Retention = "retention";

    /// <summary>Someone chose "Delete forever".</summary>
    public const string Manual = "manual";
}

/// <summary>LIB-08: a guide came back from the trash.</summary>
[EventName("guide.restored")]
public sealed record GuideRestored(Guid GuideId, string Title) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);
}

/// <summary>LIB-08: a guide left the trash for good, with its steps, links and exports.</summary>
[EventName("guide.purged")]
public sealed record GuidePurged(Guid GuideId, string Title, string Reason) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["reason"] = Reason };
}

/// <summary>LIB-03 and LIB-08: a folder went to the trash with everything in it.</summary>
[EventName("folder.deleted")]
public sealed record FolderDeleted(Guid FolderId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Folder", FolderId, Name);
}

/// <summary>LIB-08: a folder came back from the trash with everything deleted with it.</summary>
[EventName("folder.restored")]
public sealed record FolderRestored(Guid FolderId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Folder", FolderId, Name);
}

/// <summary>LIB-08: a folder left the trash for good, with everything deleted with it.</summary>
[EventName("folder.purged")]
public sealed record FolderPurged(Guid FolderId, string Name, string Reason) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Folder", FolderId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["reason"] = Reason };
}

/// <summary>LIB-03: a folder was made. <see cref="ParentId"/> is null at the top level.</summary>
[EventName("folder.created")]
public sealed record FolderCreated(Guid FolderId, string Name, Guid? ParentId) : DomainEvent;

/// <summary>LIB-03: a folder was renamed.</summary>
[EventName("folder.renamed")]
public sealed record FolderRenamed(Guid FolderId, string Name, string PreviousName) : DomainEvent;

/// <summary>LIB-03: a folder moved with everything in it, which changes what its folders above pass down to it.</summary>
[EventName("folder.moved")]
public sealed record FolderMoved(Guid FolderId, string Name, Guid? FromParentId, Guid? ToParentId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Folder", FolderId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["from"] = FromParentId?.ToString() ?? "top",
        ["to"] = ToParentId?.ToString() ?? "top",
    };
}

/// <summary>USR-06: a folder became Restricted (only grants on it or below count inside it) or stopped being so.</summary>
[EventName("folder.restriction_changed")]
public sealed record FolderRestrictionChanged(Guid FolderId, string Name, string Restricted) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Folder", FolderId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["restricted"] = Restricted };
}

/// <summary>PAG-01 and LIB-08: a page moved to the trash.</summary>
[EventName("page.deleted")]
public sealed record PageDeleted(Guid PageId, string Title) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);
}

/// <summary>PAG-01 and LIB-08: a page came back from the trash.</summary>
[EventName("page.restored")]
public sealed record PageRestored(Guid PageId, string Title) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);
}

/// <summary>PAG-01 and LIB-08: a page was deleted for good.</summary>
[EventName("page.purged")]
public sealed record PagePurged(Guid PageId, string Title, string Reason) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["reason"] = Reason };
}

/// <summary>COL-04 (ADR 0058): how many approvals a folder requires before readers get a change to a guide in it.</summary>
[EventName("folder.approvals_changed")]
public sealed record FolderApprovalsChanged(Guid FolderId, string Name, int Previous, int Required) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Folder", FolderId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["previous"] = Previous.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["required"] = Required.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>LIB-03: a guide moved to another folder, which changes who can see it.</summary>
[EventName("guide.moved")]
public sealed record GuideMoved(Guid GuideId, string Title, Guid FromFolderId, Guid ToFolderId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["from"] = FromFolderId.ToString(),
        ["to"] = ToFolderId.ToString(),
    };
}

/// <summary>LIB-04: an admin renamed a tag; every item keeps it under the new name.</summary>
[EventName("tag.renamed")]
public sealed record TagRenamed(Guid TagId, string Name, string PreviousName) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Tag", TagId, Name);
}

/// <summary>LIB-04: an admin deleted a tag; it is taken off every item.</summary>
[EventName("tag.deleted")]
public sealed record TagDeleted(Guid TagId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Tag", TagId, Name);
}

/// <summary>
/// LIB-09 (ADR 0032): a bulk action finished, completed or failed: what it did and to how many guides. Each guide it
/// changed has its own event as well (guide.moved, guide.deleted, share.created and so on). <see cref="Parameters"/>
/// holds what the action was given, without personal data: <c>folderId</c>, <c>userId</c>, <c>permission</c> or
/// <c>format</c>. Counts are strings, as every audit detail is.
/// </summary>
[EventName("bulk.finished")]
public sealed record BulkActionFinished(
    Guid BulkActionId,
    string Action,
    string Status,
    string Requested,
    string Done,
    string Skipped,
    IReadOnlyDictionary<string, string> Parameters) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("BulkAction", BulkActionId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>(Parameters)
    {
        ["action"] = Action,
        ["status"] = Status,
        ["requested"] = Requested,
        ["done"] = Done,
        ["skipped"] = Skipped,
    };
}
