using Microsoft.AspNetCore.Identity;

namespace Nabu.Infrastructure.Identity;

/// <summary>USR-01: an ASP.NET Identity user with a display name, time zone and culture. The user name is the email.</summary>
public sealed class NabuUser : IdentityUser<Guid>
{
    public const int DisplayNameMaxLength = 100;

    public NabuUser()
    {
        Id = Guid.CreateVersion7();
        SecurityStamp = Guid.NewGuid().ToString();
    }

    [PersonalData]
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>IANA time zone id, e.g. <c>Europe/London</c>.</summary>
    [PersonalData]
    public string TimeZone { get; set; } = "UTC";

    /// <summary>Culture name for dates and numbers, e.g. <c>en-GB</c>.</summary>
    [PersonalData]
    public string Culture { get; set; } = "en-GB";

    /// <summary>BRD-06: light, dark or as the device is set (ADR 0030).</summary>
    public Nabu.Core.Accounts.ColourMode ColourMode { get; set; }

    public string? AvatarBlobKey { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>
    /// USR-08 (ADR 0035): the account cannot sign in or use tokens since then (deactivated in every workspace it belonged
    /// to); null while active.
    /// </summary>
    public DateTime? DeactivatedUtc { get; set; }

    /// <summary>
    /// SEC-08 (ADR 0037): the identity of a workspace API key, not a person. It has no password, email or external
    /// login, can never sign in, and is a member of the key's workspace only.
    /// </summary>
    public bool IsServiceAccount { get; set; }

    /// <summary>
    /// ADM-09 (ADR 0044): when the person's data was erased. The row stays, anonymised and locked, because guides,
    /// grants and the audit log refer to it; null for everyone else.
    /// </summary>
    public DateTime? ErasedUtc { get; set; }
}
