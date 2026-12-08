namespace Nabu.Core.Analytics;

/// <summary>
/// ANL-06 (ADR 0063): what a workspace records about who reads its guides. Stored as numbers: never renumber. The
/// default, for new and upgraded workspaces alike, is <see cref="Anonymous"/>: data protection by default.
/// </summary>
public enum AnalyticsMode
{
    /// <summary>Views and unique viewers are counted; nobody is named, and a viewer cannot be followed from one day to the next.</summary>
    Anonymous = 0,

    /// <summary>As <see cref="Anonymous"/>, and the guide's managers also see which of the workspace's people read it (ANL-02).</summary>
    Named = 1,

    /// <summary>Nothing is recorded.</summary>
    Off = 2,
}

/// <summary>Where a guide was read.</summary>
public enum ViewSource
{
    /// <summary>The guide's own page in Nabu, by someone signed in.</summary>
    Viewer = 0,

    /// <summary>Its share link (SHR-02).</summary>
    ShareLink = 1,

    /// <summary>Its share link, shown inside another site (SHR-06).</summary>
    Embed = 2,
}

/// <summary>
/// ANL-01 and ANL-02 (ADR 0063): one reading of a guide. <see cref="VisitorHash"/> tells readers apart within one day
/// only (a keyed hash under that day's salt, which is deleted the next day); <see cref="UserId"/> is kept only in a
/// workspace whose analytics are <see cref="AnalyticsMode.Named"/>, and only for someone signed in. Kept for
/// <c>Analytics:ViewRetentionDays</c>; the counts live on in <see cref="GuideViewDay"/>.
/// </summary>
public sealed class GuideView
{
    public const int VisitorHashLength = 16;

    public long Id { get; set; }

    public Guid GuideId { get; set; }

    public Guid WorkspaceId { get; set; }

    public DateTime ViewedUtc { get; set; }

    public byte[] VisitorHash { get; set; } = [];

    public Guid? UserId { get; set; }

    public ViewSource Source { get; set; }
}

/// <summary>
/// ANL-01 and ANL-03 (ADR 0063): a guide's readings on one day (UTC), kept as long as the guide: how many, and by how
/// many different readers that day. Counts only; nobody is in it.
/// </summary>
public sealed class GuideViewDay
{
    public Guid GuideId { get; set; }

    public DateOnly Day { get; set; }

    public Guid WorkspaceId { get; set; }

    public int Views { get; set; }

    public int Visitors { get; set; }
}

/// <summary>ANL-01 and LIB-06 (ADR 0063): a guide's readings since it was first read, for its page and the library's order.</summary>
public sealed class GuideViewTotal
{
    public Guid GuideId { get; set; }

    public Guid WorkspaceId { get; set; }

    public long Views { get; set; }

    public DateTime LastViewedUtc { get; set; }
}

/// <summary>
/// ADR 0063: the secret of one day (UTC) that readers' hashes are made with. A day's salt is deleted once the day is
/// over, so no reader can be recognised from one day to the next, nor their address worked out from a hash.
/// </summary>
public sealed class AnalyticsSalt
{
    public const int Length = 32;

    public DateOnly Day { get; set; }

    public byte[] Salt { get; set; } = [];
}
