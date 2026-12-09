namespace Nabu.Core.Events;

/// <summary>PAG-01 and EXT-03 (ADR 0074): a page was made, from <see cref="Template"/>.</summary>
[EventName("page.created")]
public sealed record PageCreated(Guid PageId, string Title, string Template) : DomainEvent;

/// <summary>
/// ADR 0074: the page's own fields changed. <see cref="Fields"/> names them (<c>title</c>, <c>tags</c>), as
/// <see cref="GuideUpdated"/> does for guides.
/// </summary>
[EventName("page.updated")]
public sealed record PageUpdated(Guid PageId, string Title, IReadOnlyList<string> Fields) : DomainEvent;

/// <summary>LIB-03 for pages (ADR 0074): a page moved into another folder, which changes who can see it.</summary>
[EventName("page.moved")]
public sealed record PageMoved(Guid PageId, string Title, Guid FromFolderId, Guid ToFolderId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["from"] = FromFolderId.ToString(),
        ["to"] = ToFolderId.ToString(),
    };
}

/// <summary>
/// EDT-12 for pages (ADR 0074): a block of the page was added, changed, removed or moved. Only pushes back the page's
/// next automatic version; webhooks hear of the change once editing is quiet, as <see cref="PageUpdated"/> with
/// <c>blocks</c>.
/// </summary>
[EventName("page.blocks_changed")]
public sealed record PageBlocksChanged(Guid PageId) : DomainEvent;

/// <summary>EDT-12 and COL-04 for pages: the page's status changed (Draft, Published, In review, Archived).</summary>
[EventName("page.status_changed")]
public sealed record PageStatusChanged(Guid PageId, string Title, string PreviousStatus, string Status) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["previousStatus"] = PreviousStatus, ["status"] = Status };
}

/// <summary>EXT-03 for pages: the page is published to its readers (set to Published, or approved in a folder that requires approvals).</summary>
[EventName("page.published")]
public sealed record PagePublished(Guid PageId, string Title, int? Number) : DomainEvent;

/// <summary>EDT-12 for pages: someone kept the page as it is under a name.</summary>
[EventName("page.version_saved")]
public sealed record PageVersionSaved(Guid PageId, string Title, int Number, string Name) : DomainEvent;

/// <summary>EDT-12 for pages: the page was put back as version <see cref="Number"/>; <see cref="BeforeNumber"/> keeps how it was.</summary>
[EventName("page.version_restored")]
public sealed record PageVersionRestored(Guid PageId, string Title, int Number, int? BeforeNumber) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
