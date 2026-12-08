using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Configuration;

/// <summary>
/// SEC-16: the single Entra app registration used for "Sign in with Microsoft" (delegated) and for sending email
/// through Microsoft Graph (application permission, client credentials). It proves who it is with a client secret or,
/// SEC-19, a certificate. Section <c>Authentication:Microsoft</c>.
/// </summary>
public sealed class MicrosoftAuthenticationOptions
{
    public const string SectionName = "Authentication:Microsoft";

    public bool Enabled { get; set; } = true;

    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    /// <summary>A tenant ID or domain, or <c>common</c> / <c>organizations</c> for multi-tenant sign-in.</summary>
    public string TenantId { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    /// <summary>Secret: supply as <c>Authentication__Microsoft__ClientSecret</c>, never in a committed file.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// ADM-11: the day the client secret expires, as the Entra admin centre shows it, so admins are warned in time
    /// (a banner from 30 days before, a daily email from 7 days before). Not needed with a certificate, whose expiry is
    /// read from the certificate itself.
    /// </summary>
    public DateOnly? ClientSecretExpiresOn { get; set; }

    /// <summary>SEC-19: a certificate instead of <see cref="ClientSecret"/>, for sign-in and Graph email.</summary>
    public EntraCertificateOptions Certificate { get; set; } = new();

    public string CallbackPath { get; set; } = "/signin-oidc";

    /// <summary>If not empty, only users from these tenants may sign in.</summary>
    public List<string> AllowedTenantIds { get; set; } = [];

    public bool AutoProvisionUsers { get; set; } = true;

    public string DefaultRole { get; set; } = "Viewer";

    /// <summary>
    /// The role given to people who join automatically from a bound tenant: Viewer, Editor or Admin. Owner is never
    /// granted automatically.
    /// </summary>
    public bool TryGetDefaultRole(out WorkspaceRole role) =>
        Enum.TryParse(DefaultRole, ignoreCase: true, out role) && !int.TryParse(DefaultRole, out _)
            && role is WorkspaceRole.Viewer or WorkspaceRole.Editor or WorkspaceRole.Admin;

    /// <summary>True when the tenant may sign in: <see cref="AllowedTenantIds"/> is empty or lists it.</summary>
    public bool IsTenantAllowed(string tenantId) =>
        AllowedTenantIds.Count == 0 || AllowedTenantIds.Any(t => string.Equals(EntraTenants.Normalize(t), EntraTenants.Normalize(tenantId), StringComparison.Ordinal));

    /// <summary>Tenant values that work for multi-tenant sign-in but not for client credentials.</summary>
    public static bool IsMultiTenantAlias(string? tenant) =>
        tenant is not null && (tenant.Equals("common", StringComparison.OrdinalIgnoreCase)
            || tenant.Equals("organizations", StringComparison.OrdinalIgnoreCase)
            || tenant.Equals("consumers", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// SEC-19 (ADR 0039): the certificate the app registration authenticates with, from a PFX file (for example a Docker
/// secret) or, on Windows, from the certificate store by thumbprint. Section <c>Authentication:Microsoft:Certificate</c>.
/// </summary>
public sealed class EntraCertificateOptions
{
    /// <summary>A PFX (PKCS #12) file with the certificate and its private key, such as <c>/run/secrets/entra_certificate.pfx</c>.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Secret: the PFX file's password, as <c>Authentication__Microsoft__Certificate__Password</c>; empty if it has none.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>The thumbprint of a certificate with its private key in the "Personal" (My) certificate store, instead of a file.</summary>
    public string Thumbprint { get; set; } = string.Empty;

    /// <summary>Which store <see cref="Thumbprint"/> is looked up in: CurrentUser (the default) or LocalMachine.</summary>
    public string StoreLocation { get; set; } = "CurrentUser";

    /// <summary>Whether a certificate is configured (a file or a thumbprint).</summary>
    public bool IsSet => !string.IsNullOrWhiteSpace(Path) || !string.IsNullOrWhiteSpace(Thumbprint);
}

/// <summary>SEC-16: Microsoft Entra tenant identifiers.</summary>
public static class EntraTenants
{
    /// <summary>The tenant that every personal Microsoft account (outlook.com, live.com) signs in from.</summary>
    public const string PersonalAccounts = "9188040d-6c67-4c5b-b112-36a304b66dad";

    /// <summary>Returns the tenant ID in lower-case "D" format, or null if it is not a GUID.</summary>
    public static string? Normalize(string? tenantId) =>
        Guid.TryParse(tenantId, out var id) ? id.ToString("D") : null;

    /// <summary>
    /// True for a work or school tenant. Personal accounts all share one tenant, so binding it to a workspace would let
    /// anyone with a Microsoft account join.
    /// </summary>
    public static bool IsOrganisation(string? tenantId) =>
        Normalize(tenantId) is { } id && !string.Equals(id, PersonalAccounts, StringComparison.Ordinal);
}
