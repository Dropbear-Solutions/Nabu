namespace Nabu.Core.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): the honey traps: bait that nobody using Nabu normally ever touches, so whoever does is up to
/// something. Stored as numbers, so never renumbered.
/// </summary>
public enum HoneyTrapKind : byte
{
    /// <summary>An address Nabu does not have and attackers' tools ask for, such as <c>/.env</c> (<see cref="DecoyAddresses"/>).</summary>
    DecoyAddress = 1,

    /// <summary>A link on every page that nobody can see and robots.txt says not to follow, followed by a crawler.</summary>
    HiddenLink = 2,

    /// <summary>A field of the public forms that nobody can see, filled in by a bot.</summary>
    HiddenField = 3,

    /// <summary>A sign-in, or a password reset, with an email address the operator planted and no account has.</summary>
    DecoyAccount = 4,

    /// <summary>An API call with a token the operator planted, which never worked.</summary>
    DecoyToken = 5,

    /// <summary>A guide or page the operator planted, opened by someone signed in.</summary>
    DecoyGuide = 6,
}

/// <summary>SEC-20: whom a honey trap blocks (<c>HoneyTraps:Block</c>, or a trap's own <c>Block</c>).</summary>
public enum HoneyTrapBlock
{
    /// <summary>The account when someone is signed in, otherwise the IP address.</summary>
    UserOrAddress,

    /// <summary>The account, when someone is signed in, and the IP address as well.</summary>
    Both,

    /// <summary>The account only: a visitor who is not signed in is reported, not blocked.</summary>
    User,

    /// <summary>The IP address only, whoever is signed in.</summary>
    Address,

    /// <summary>Nobody: the trap only sends its alert.</summary>
    None,
}

/// <summary>SEC-20: why a honey trap blocked nobody, or not everybody its settings name.</summary>
public enum HoneyTrapRestraint : byte
{
    None = 0,

    /// <summary>Its settings say that it only alerts (<see cref="HoneyTrapBlock.None"/>).</summary>
    AlertOnly = 1,

    /// <summary>The person or the address is on the operator's lists of those never blocked.</summary>
    NeverBlocked = 2,

    /// <summary>
    /// The address is on a private network, this machine's or a proxy's: it is not one visitor's, and blocking it could
    /// shut everybody out.
    /// </summary>
    LocalAddress = 3,

    /// <summary>A link on a page led them there, so it may not be their own doing: anyone can write such a link.</summary>
    FollowedLink = 4,

    /// <summary>Nobody is signed in, or the address is not known, and that is all the settings would have blocked.</summary>
    NobodyKnown = 5,
}

/// <summary>SEC-20: what became of an incident's alert email.</summary>
public enum HoneyTrapAlert : byte
{
    Waiting = 0,
    Sent = 1,

    /// <summary>Held back because there were too many in the hour; the next summary tells of it.</summary>
    Held = 2,

    /// <summary>Told of in a summary.</summary>
    Summarised = 3,
}

/// <summary>
/// SEC-20 (ADR 0091): a honey trap that was triggered: which, by whom and from where, and what was blocked. It holds
/// personal data (an account, an address, a browser), so it is kept for <c>HoneyTraps:RetentionDays</c> only and is part
/// of a person's data (ADM-09).
/// </summary>
public sealed class HoneyTrapIncident
{
    public const int WhatMaxLength = 300;
    public const int MethodMaxLength = 10;
    public const int AddressMaxLength = 45;
    public const int UserAgentMaxLength = 300;
    public const int ReferrerMaxLength = 300;
    public const int CountryMaxLength = 2;
    public const int RayIdMaxLength = 40;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public DateTime OccurredUtc { get; set; }

    public HoneyTrapKind Trap { get; set; }

    /// <summary>What was touched: the address asked for, the form, the planted account, the start of the token, the guide's title.</summary>
    public string What { get; set; } = string.Empty;

    /// <summary>The request's HTTP method.</summary>
    public string? Method { get; set; }

    /// <summary>Who was signed in (a person, or an API key's service account), if anybody.</summary>
    public Guid? UserId { get; set; }

    /// <summary>The visitor's IP address (after a trusted proxy's headers, DEP-18).</summary>
    public string? ClientIp { get; set; }

    public string? UserAgent { get; set; }

    /// <summary>The page a link was followed from, when the browser said.</summary>
    public string? Referrer { get; set; }

    /// <summary>Behind Cloudflare: the visitor's country, two letters.</summary>
    public string? Country { get; set; }

    /// <summary>Behind Cloudflare: the request's Ray ID, which finds it in Cloudflare's logs.</summary>
    public string? RayId { get; set; }

    public bool UserBlocked { get; set; }

    public bool AddressBlocked { get; set; }

    public HoneyTrapRestraint Restraint { get; set; }

    public HoneyTrapAlert Alert { get; set; }

    public DateTime? AlertedUtc { get; set; }
}

/// <summary>
/// SEC-20 (ADR 0091): an account or an IP address that is blocked now. A block that ends, because its time is up or
/// someone lifts it, is deleted; the incidents and the audit log keep the history.
/// </summary>
public sealed class AccessBlock
{
    /// <summary>An IPv6 network as text (<c>2001:db8:1:2::/64</c>).</summary>
    public const int NetworkMaxLength = 50;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>The blocked account; null when an address is blocked.</summary>
    public Guid? UserId { get; set; }

    /// <summary>The blocked address (<see cref="VisitorNetwork"/> as text); null when an account is blocked.</summary>
    public string? Network { get; set; }

    public HoneyTrapKind Trap { get; set; }

    public Guid IncidentId { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>When it ends by itself; null when someone has to lift it (always so for an account).</summary>
    public DateTime? ExpiresUtc { get; set; }

    /// <summary>When the address was put on Cloudflare's Zero Trust list; null while it is not on it.</summary>
    public DateTime? CloudflareUtc { get; set; }
}
