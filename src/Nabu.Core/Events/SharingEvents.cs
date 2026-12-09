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

/// <summary>SHR-02: a share link was created, or its access changed (<see cref="PreviousAccess"/> set).</summary>
[EventName("link.changed")]
public sealed record ShareLinkChanged(Guid GuideId, string Title, Guid LinkId, string Access, string? PreviousAccess) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => PreviousAccess is null
        ? new Dictionary<string, string> { ["guideId"] = GuideId.ToString(), ["access"] = Access }
        : new Dictionary<string, string> { ["guideId"] = GuideId.ToString(), ["access"] = Access, ["previousAccess"] = PreviousAccess };
}

/// <summary>
/// SHR-04 and SHR-05 (ADR 0060): a share link's password was set, changed or removed, or its expiry changed.
/// <see cref="Password"/> is <c>set</c>, <c>removed</c> or <c>unchanged</c>; <see cref="Expires"/> is a UTC time
/// (ISO 8601) or <c>never</c>. The password itself is never recorded.
/// </summary>
[EventName("link.protection_changed")]
public sealed record ShareLinkProtectionChanged(Guid GuideId, string Title, Guid LinkId, string Password, string Expires) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["guideId"] = GuideId.ToString(), ["password"] = Password, ["expires"] = Expires };
}

/// <summary>
/// SHR-06 (ADR 0075): the sites that may show a guide through its share link, in addition to the workspace's, changed.
/// <see cref="Sites"/> is the new list, separated by spaces, or <c>none</c>.
/// </summary>
[EventName("link.embed_sites_changed")]
public sealed record ShareLinkEmbedSitesChanged(Guid GuideId, string Title, Guid LinkId, string Sites) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["guideId"] = GuideId.ToString(), ["sites"] = Sites };
}

/// <summary>SHR-11 (ADR 0060): an admin turned off every share link of the workspace (or every link anyone could open) at once.</summary>
[EventName("link.revoked_all")]
public sealed record ShareLinksRevokedAll(int Count, string Scope) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Workspace", null, null);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["count"] = Count.ToString(System.Globalization.CultureInfo.InvariantCulture), ["scope"] = Scope };
}

[EventName("link.revoked")]
public sealed record ShareLinkRevoked(Guid GuideId, string Title, Guid LinkId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("ShareLink", LinkId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["guideId"] = GuideId.ToString() };
}

/// <summary>ADM-04: an export was requested (EXP-01 and later formats).</summary>
[EventName("export.requested")]
public sealed record ExportRequested(Guid GuideId, string Title, Guid ExportId, string Format) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["exportId"] = ExportId.ToString(), ["format"] = Format };
}
