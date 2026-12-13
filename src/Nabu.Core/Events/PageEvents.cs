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

/// <summary>EDT-12 for pages: someone kept the page as it is as a version, with a name or (null) without one.</summary>
[EventName("page.version_saved")]
public sealed record PageVersionSaved(Guid PageId, string Title, int Number, string? Name) : DomainEvent;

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

/// <summary>COL-04 for pages (ADR 0074): someone sent version <see cref="Number"/> of a page to the named reviewers.</summary>
[EventName("page.review_requested")]
public sealed record PageReviewRequested(Guid PageId, string Title, Guid ReviewId, int Number, IReadOnlyList<Guid> ReviewerIds) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["reviewers"] = ReviewerIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// COL-04 for pages: a reviewer approved the version under review or asked for changes. <see cref="Published"/> is true
/// for the approval that published it.
/// </summary>
[EventName("page.review_decided")]
public sealed record PageReviewDecided(Guid PageId, string Title, Guid ReviewId, int Number, string Decision, bool Published, Guid? RequestedById) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["decision"] = Decision,
        ["published"] = Published ? "true" : "false",
    };
}

/// <summary>COL-04 for pages: someone who edits the page took its review back.</summary>
[EventName("page.review_withdrawn")]
public sealed record PageReviewWithdrawn(Guid PageId, string Title, Guid ReviewId, int Number) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Page", PageId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>PAG-05 and ADM-04: an admin saved a page as a template of the workspace. Audited.</summary>
[EventName("page_template.saved")]
public sealed record PageTemplateSaved(Guid TemplateId, string Name, Guid PageId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("PageTemplate", TemplateId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["pageId"] = PageId.ToString() };
}

/// <summary>PAG-05 and ADM-04: an admin deleted one of the workspace's page templates. Audited.</summary>
[EventName("page_template.deleted")]
public sealed record PageTemplateDeleted(Guid TemplateId, string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("PageTemplate", TemplateId, Name);
}
