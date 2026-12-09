namespace Nabu.Core.Events;

/// <summary>SHR-01: a guide shared with a person, or their share changed (<see cref="PreviousPermission"/> set).</summary>
[EventName("share.created")]
public sealed record ShareCreated(Guid GuideId, string Title, Guid UserId, string Permission, string? PreviousPermission) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => PreviousPermission is null
        ? new Dictionary<string, string> { ["userId"] = UserId.ToString(), ["permission"] = Permission }
        : new Dictionary<string, string> { ["userId"] = UserId.ToString(), ["permission"] = Permission, ["previousPermission"] = PreviousPermission };
}

[EventName("share.removed")]
public sealed record ShareRemoved(Guid GuideId, string Title, Guid UserId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["userId"] = UserId.ToString() };
}

/// <summary>
/// SHR-02: a share link was created, or its access changed (<see cref="PreviousAccess"/> set). ADR 0074: the link of a
/// page has <see cref="PageId"/> and no <see cref="GuideId"/>, as have the other link events.
/// </summary>
[EventName("link.changed")]
public sealed record ShareLinkChanged(Guid? GuideId, string Title, Guid LinkId, string Access, string? PreviousAccess, Guid? PageId = null) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails
    {
        get
        {
            var details = ShareLinkItem.Details(GuideId, PageId);
            details["access"] = Access;
            if (PreviousAccess is not null)
            {
                details["previousAccess"] = PreviousAccess;
            }

            return details;
        }
    }
}

/// <summary>ADR 0074: how the link events name what the link opens in the audit log.</summary>
internal static class ShareLinkItem
{
    public static Dictionary<string, string> Details(Guid? guideId, Guid? pageId) => pageId is { } page
        ? new Dictionary<string, string> { ["pageId"] = page.ToString() }
        : new Dictionary<string, string> { ["guideId"] = (guideId ?? Guid.Empty).ToString() };
}

/// <summary>
/// SHR-04 and SHR-05 (ADR 0060): a share link's password was set, changed or removed, or its expiry changed.
/// <see cref="Password"/> is <c>set</c>, <c>removed</c> or <c>unchanged</c>; <see cref="Expires"/> is a UTC time
/// (ISO 8601) or <c>never</c>. The password itself is never recorded.
/// </summary>
[EventName("link.protection_changed")]
public sealed record ShareLinkProtectionChanged(Guid? GuideId, string Title, Guid LinkId, string Password, string Expires, Guid? PageId = null) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails
    {
        get
        {
            var details = ShareLinkItem.Details(GuideId, PageId);
            details["password"] = Password;
            details["expires"] = Expires;
            return details;
        }
    }
}

/// <summary>
/// SHR-06 (ADR 0075): the sites that may show a guide or (ADR 0074) a page through its share link, in addition to the
/// workspace's, changed. <see cref="Sites"/> is the new list, separated by spaces, or <c>none</c>.
/// </summary>
[EventName("link.embed_sites_changed")]
public sealed record ShareLinkEmbedSitesChanged(Guid? GuideId, string Title, Guid LinkId, string Sites, Guid? PageId = null) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails
    {
        get
        {
            var details = ShareLinkItem.Details(GuideId, PageId);
            details["sites"] = Sites;
            return details;
        }
    }
}

/// <summary>
/// SHR-11 (ADR 0060): an admin turned off every share link of the workspace (or every link anyone could open) at once:
/// those of its guides and (ADR 0074) of its pages.
/// </summary>
[EventName("link.revoked_all")]
public sealed record ShareLinksRevokedAll(int Count, string Scope) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Workspace", null, null);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["count"] = Count.ToString(System.Globalization.CultureInfo.InvariantCulture), ["scope"] = Scope };
}

[EventName("link.revoked")]
public sealed record ShareLinkRevoked(Guid? GuideId, string Title, Guid LinkId, Guid? PageId = null) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => ShareLinkItem.Details(GuideId, PageId);
}

/// <summary>ADM-04: an export was requested (EXP-01 and later formats); ADR 0074: of a page when <see cref="PageId"/> is set.</summary>
[EventName("export.requested")]
public sealed record ExportRequested(Guid? GuideId, string Title, Guid ExportId, string Format, Guid? PageId = null) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => PageId is { } page ? new("Page", page, Title) : new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["exportId"] = ExportId.ToString(), ["format"] = Format };
}
