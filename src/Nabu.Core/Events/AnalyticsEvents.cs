using Nabu.Core.Analytics;
using Nabu.Core.Permissions;

namespace Nabu.Core.Events;

/// <summary>
/// ANL-01, ANL-02 and ANL-06 (ADR 0063, amended by ADR 0080): someone read a guide or a page, and the reading may be
/// counted. Raised by the request that showed it, with no more than the workspace's analytics allow: the reader is the
/// day's hash (<see cref="VisitorHash"/>), named (<see cref="ReaderUserId"/>) only where the workspace names its
/// readers and only for one of its members. It never carries the address or browser the hash was made from
/// (<see cref="IAnonymousEvent"/>). The analytics subscriber counts it, once, by its outbox message.
/// </summary>
[EventName(Name)]
public sealed record ItemViewed(
    ItemType ItemType,
    Guid ItemId,
    DateTime ViewedUtc,
    byte[] VisitorHash,
    Guid? ReaderUserId,
    ViewSource Source,
    ViewerMode? Mode) : DomainEvent, IAnonymousEvent
{
    /// <summary>The event's stable name.</summary>
    public const string Name = "item.viewed";
}
