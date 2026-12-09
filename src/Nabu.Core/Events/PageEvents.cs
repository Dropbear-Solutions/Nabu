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
