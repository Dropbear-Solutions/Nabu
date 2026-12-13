namespace Nabu.Core.Workspaces;

/// <summary>Access level of a share link (SHR-02); the workspace default is set in ADM-02.</summary>
public enum LinkAccess
{
    /// <summary>Only signed-in members of the guide's workspace can open the link.</summary>
    Workspace = 0,

    /// <summary>Anyone with the link can open it without signing in.</summary>
    Anyone = 1,
}

/// <summary>USR-02: a workspace (tenant). Guides, members and invitations belong to exactly one workspace.</summary>
public sealed class Workspace
{
    public const int NameMaxLength = 100;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// USR-11 (ADR 0034): the workspace's name in library and admin addresses (<c>/w/{slug}/…</c>): lower-case letters,
    /// digits and hyphens, unique on the server. Null until it has been given one.
    /// </summary>
    public string? Slug { get; set; }

    public const int SlugMaxLength = 60;

    public string? LogoBlobKey { get; set; }

    /// <summary>BRD-02 (ADR 0061): the workspace's colour on its exports, <c>#rrggbb</c>; Nabu's blue when null.</summary>
    public string? BrandColour { get; set; }

    /// <summary>BRD-02 (ADR 0061): a line of text at the foot of every page of its PDF and Word exports, and of HTML ones.</summary>
    public string? ExportFooter { get; set; }

    /// <summary>
    /// BRD-04 (ADR 0066): whether shared guides (share links, embeds) and (ADR 0080) PDF, Word and HTML exports say
    /// "Made with Nabu". A setting, not a paywall;
    /// the link to Nabu's source code stays whatever it says (AGPL-3.0, ADR 0002).
    /// </summary>
    public bool ShowNabuCredit { get; set; } = true;

    /// <summary>ANL-06 (ADR 0063): what is recorded about who reads the workspace's guides; anonymous counts by default.</summary>
    public Nabu.Core.Analytics.AnalyticsMode AnalyticsMode { get; set; }

    public LinkAccess DefaultLinkAccess { get; set; } = LinkAccess.Workspace;

    /// <summary>
    /// ADM-03 (ADR 0044): whether share links can be open to anyone. Off, such links stop working (they are kept, and work
    /// again if it is turned back on) and new ones cannot be made; links for the workspace's members still work.
    /// </summary>
    public bool AllowPublicLinks { get; set; } = true;

    /// <summary>
    /// ADM-03 (ADR 0044): whether people from outside (Guests, USR-07) can be invited. Off, nobody can be invited as a
    /// Guest, and the workspace's Guests lose access to it (their memberships are kept, and count again if it is turned
    /// back on).
    /// </summary>
    public bool AllowGuests { get; set; } = true;

    /// <summary>
    /// ADM-03 (ADR 0075): share links that anyone can open must ask for a password. Links made before keep working as
    /// they are (<see cref="LinkPolicy"/>).
    /// </summary>
    public bool RequirePublicLinkPassword { get; set; }

    /// <summary>
    /// ADM-03 and SHR-05 (ADR 0075): share links stop working at most this many days after the day they are set (1 to
    /// <see cref="LinkPolicy.MaxDays"/>); null for no limit. Links made before keep their expiry.
    /// </summary>
    public int? MaxLinkExpiryDays { get; set; }

    /// <summary>
    /// SHR-06 (ADR 0060): the sites that may show this workspace's guides in a frame, as origins
    /// (<c>https://intranet.example.com</c>, or <c>https://*.example.com</c>), one per line; none when null.
    /// </summary>
    public string? EmbedOrigins { get; set; }

    public const int EmbedOriginsMaxLength = 2000;

    /// <summary>SEC-16: Microsoft Entra tenant whose users may join automatically (AutoProvisionUsers).</summary>
    public string? EntraTenantId { get; set; }

    /// <summary>LIB-08: days a deleted item stays in the trash; null means the server default (Storage:DeletedGuideRetentionDays).</summary>
    public int? TrashRetentionDays { get; set; }

    /// <summary>LIB-08: a workspace keeps deleted items at least a day, so a deletion can always be undone.</summary>
    public const int MinTrashRetentionDays = 1;

    public const int MaxTrashRetentionDays = 3650;

    /// <summary>GEN-05: new guides crop each screenshot to the area around what was clicked (the original is kept).</summary>
    public bool AutoZoom { get; set; } = true;

    /// <summary>
    /// SEC-03 (ADR 0036): members who sign in with a password must set up two-factor sign-in before they enter the
    /// workspace. People who sign in only through Microsoft or another identity provider are not asked.
    /// </summary>
    public bool RequireTwoFactor { get; set; }

    /// <summary>PRV-07 (ADR 0043): whether the unredacted originals of screenshots are kept (for Owners and Admins) or not.</summary>
    public Nabu.Core.Privacy.OriginalsPolicy OriginalsPolicy { get; set; }

    /// <summary>PRV-07: under <see cref="Nabu.Core.Privacy.OriginalsPolicy.KeepNone"/>, the days a screenshot's redactions can be reviewed before they are flattened.</summary>
    public int RedactionReviewDays { get; set; } = DefaultRedactionReviewDays;

    public const int DefaultRedactionReviewDays = 7;

    public const int MaxRedactionReviewDays = 30;

    /// <summary>PRV-03 (ADR 0042): which detectors run (<see cref="Nabu.Core.Privacy.RedactionSettings"/> as JSON); null for the defaults.</summary>
    public string? RedactionSettingsJson { get; set; }

    public const int RedactionSettingsJsonMaxLength = 2000;

    public DateTime CreatedUtc { get; set; }
}

/// <summary>USR-03 and USR-07: workspace roles, ordered from least to most privileged. Stored as numbers: never renumber.</summary>
public enum WorkspaceRole
{
    /// <summary>
    /// USR-07: someone from outside who sees only what is shared with them, through "Shared with me": never the
    /// library, search beyond it, or the member list (ADR 0025). Below Viewer so every <c>&gt;=</c> check stays right.
    /// </summary>
    Guest = -1,

    Viewer = 0,
    Editor = 1,
    Admin = 2,
    Owner = 3,
}

/// <summary>A user's membership of a workspace.</summary>
public sealed class WorkspaceMember
{
    public Guid WorkspaceId { get; set; }

    public Guid UserId { get; set; }

    public WorkspaceRole Role { get; set; }

    public DateTime JoinedUtc { get; set; }

    /// <summary>USR-08 (ADR 0035): deactivated in this workspace since then, with their content reassigned; null while active.</summary>
    public DateTime? DeactivatedUtc { get; set; }
}

/// <summary>USR-04: an invitation by email. Only a SHA-256 hash of the emailed token is stored.</summary>
public sealed class Invitation
{
    public const int EmailMaxLength = 256;

    /// <summary>Invitations expire after seven days.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public string Email { get; set; } = string.Empty;

    /// <summary>Normalized like Identity's <c>NormalizedEmail</c>, for matching accounts.</summary>
    public string NormalizedEmail { get; set; } = string.Empty;

    public WorkspaceRole Role { get; set; }

    public byte[] TokenHash { get; set; } = [];

    public Guid InvitedByUserId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime ExpiresUtc { get; set; }

    public DateTime? AcceptedUtc { get; set; }

    public Guid? AcceptedByUserId { get; set; }

    public DateTime? RevokedUtc { get; set; }

    public bool IsPending(DateTime nowUtc) => AcceptedUtc is null && RevokedUtc is null && ExpiresUtc > nowUtc;
}
