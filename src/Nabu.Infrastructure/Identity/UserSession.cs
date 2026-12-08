using Microsoft.AspNetCore.Identity;

namespace Nabu.Infrastructure.Identity;

/// <summary>
/// SEC-12 (ADR 0038): a signed-in browser. The sign-in cookie holds only this session's ID; the authentication ticket
/// is kept here, protected with Data Protection, so a session can be listed and ended from any device.
/// </summary>
public sealed class UserSession
{
    public const int UserAgentMaxLength = 300;

    public const int IpAddressMaxLength = 45;

    /// <summary>Random, never sequential: it is the key the cookie carries.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    /// <summary>The serialized authentication ticket, protected with Data Protection.</summary>
    public byte[] Ticket { get; set; } = [];

    public DateTime CreatedUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    public DateTime? ExpiresUtc { get; set; }

    /// <summary>The browser as it described itself when the session began, for the person's list of sessions.</summary>
    [PersonalData]
    public string? UserAgent { get; set; }

    /// <summary>The address the session was last used from, for the person's list of sessions.</summary>
    [PersonalData]
    public string? IpAddress { get; set; }
}
