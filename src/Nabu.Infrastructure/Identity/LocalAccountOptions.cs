namespace Nabu.Infrastructure.Identity;

/// <summary>SEC-01: <c>Authentication:LocalAccounts</c>.</summary>
public sealed class LocalAccountOptions
{
    public const string SectionName = "Authentication:LocalAccounts";

    /// <summary>Email + password sign-in. When false, people sign in with Microsoft only.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>When false (the default), new accounts are created only by accepting an invitation.</summary>
    public bool AllowSelfRegistration { get; set; }

    /// <summary>
    /// SEC-03 (ADR 0036): everyone who signs in with a password must set up two-factor sign-in before they enter any
    /// workspace. A workspace can require it on its own as well (Workspace settings); this is the server's floor.
    /// </summary>
    public bool Require2fa { get; set; }
}
