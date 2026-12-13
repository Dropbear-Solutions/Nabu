using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Configuration;

/// <summary>
/// SEC-04 (ADR 0036): sign-in with OpenID Connect identity providers other than Microsoft (which is SEC-16), such as
/// Keycloak, Okta, Google or Authentik. Section <c>Authentication:OpenIdConnect</c>; each provider is keyed by a short
/// ID made of lower-case letters, digits and hyphens, used in its callback path and login records. The brief's form,
/// an array <c>Authentication:OidcProviders</c> of objects with a <c>Name</c>, is accepted too (<see cref="Read"/>).
/// </summary>
public sealed partial class OpenIdConnectProvidersOptions
{
    public const string SectionName = "Authentication:OpenIdConnect";

    /// <summary>SEC-04: the brief's form, <c>[{ "Name": "keycloak", "Authority": ..., ... }]</c>.</summary>
    public const string ArraySectionName = "Authentication:OidcProviders";

    public Dictionary<string, OpenIdConnectProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Entries of the array form that could not be added (no name, or a name used twice), for the start-up check.</summary>
    public IReadOnlyList<string> ArrayProblems { get; private set; } = [];

    /// <summary>The providers that are switched on, by ID, in a stable order.</summary>
    public IEnumerable<(string Id, OpenIdConnectProviderOptions Provider)> Enabled() =>
        Providers.Where(p => p.Value.Enabled).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => (p.Key.ToLowerInvariant(), p.Value));

    /// <summary>The provider with this ID (any case), or null.</summary>
    public OpenIdConnectProviderOptions? Find(string? id) =>
        id is null ? null : Providers.FirstOrDefault(p => string.Equals(p.Key, id, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>The authentication scheme, and <c>AspNetUserLogins.LoginProvider</c>, of a provider.</summary>
    public static string SchemeFor(string id) => "oidc-" + id.ToLowerInvariant();

    /// <summary>The provider ID of <paramref name="scheme"/>, or null when it is not a generic provider's scheme.</summary>
    public static string? IdOf(string? scheme) =>
        scheme is not null && scheme.StartsWith("oidc-", StringComparison.Ordinal) && IsValidId(scheme[5..]) ? scheme[5..] : null;

    /// <summary>The path the provider redirects back to after sign-in.</summary>
    public static string CallbackPathFor(string id) => "/signin-oidc-" + id.ToLowerInvariant();

    /// <summary>1 to 32 lower-case letters, digits and hyphens, starting with a letter.</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>
    /// Both forms of the settings: the dictionary under <see cref="SectionName"/> and, SEC-04, the brief's array under
    /// <see cref="ArraySectionName"/>, whose <c>Name</c> is the ID and whose <c>DisplayName</c> defaults to it.
    /// </summary>
    public static OpenIdConnectProvidersOptions Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.GetSection(SectionName).Get<OpenIdConnectProvidersOptions>() ?? new();
        options.AddArrayForm(configuration);
        return options;
    }

    /// <summary>Adds the providers of the brief's array form (<see cref="ArraySectionName"/>) to <see cref="Providers"/>.</summary>
    public void AddArrayForm(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var problems = new List<string>();
        foreach (var entry in configuration.GetSection(ArraySectionName).GetChildren())
        {
            var name = entry["Name"]?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                problems.Add($"{ArraySectionName}:{entry.Key}:Name is empty: give each provider a name such as keycloak.");
                continue;
            }

            if (Providers.ContainsKey(name))
            {
                problems.Add($"{ArraySectionName}:{entry.Key}: the name '{name}' is already used by another provider.");
                continue;
            }

            var provider = entry.Get<OpenIdConnectProviderOptions>() ?? new();
            if (string.IsNullOrWhiteSpace(provider.DisplayName))
            {
                provider.DisplayName = name;
            }

            provider.SettingsPath = $"{ArraySectionName}:{entry.Key}";
            Providers[name] = provider;
        }

        ArrayProblems = problems;
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex IdPattern();
}

/// <summary>SEC-04: one OpenID Connect identity provider.</summary>
public sealed partial class OpenIdConnectProviderOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>The name on the button, as in "Sign in with {DisplayName}".</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>The issuer, whose <c>/.well-known/openid-configuration</c> describes the provider; https.</summary>
    public string Authority { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    /// <summary>Secret: supply as <c>Authentication__OpenIdConnect__Providers__{id}__ClientSecret</c>, never in a committed file.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    public List<string> Scopes { get; set; } = ["openid", "profile", "email"];

    /// <summary>
    /// An email address is matched to an invitation only when the provider says it is verified (<c>email_verified</c>).
    /// Turn off only for a provider that verifies every address but does not send the claim.
    /// </summary>
    public bool RequireVerifiedEmail { get; set; } = true;

    /// <summary>For testing against a provider on plain http (never in production).</summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>
    /// SEC-04: when not empty, only people whose email address (as the provider gives it, verified unless
    /// <see cref="RequireVerifiedEmail"/> is off) is in one of these domains can sign in or link this provider. Exact
    /// domains, such as <c>example.com</c>; a subdomain must be listed on its own.
    /// </summary>
    public List<string> AllowedEmailDomains { get; set; } = [];

    /// <summary>
    /// SEC-04: when true, someone with no account and no invitation gets an account on their first sign-in and joins
    /// <see cref="Workspace"/> with <see cref="DefaultRole"/>. Needs <see cref="AllowedEmailDomains"/>. When false (the
    /// default), only people with an account or a pending invitation can sign in.
    /// </summary>
    public bool AutoProvisionUsers { get; set; }

    /// <summary>SEC-04: the role of people who join automatically: Viewer (the default), Editor or Admin. Never Owner.</summary>
    public string DefaultRole { get; set; } = "Viewer";

    /// <summary>
    /// SEC-04: the address name (slug, USR-11) of the workspace that people who join automatically are added to. When
    /// empty, the server's only workspace; a server with several workspaces must name one.
    /// </summary>
    public string Workspace { get; set; } = string.Empty;

    /// <summary>Where the provider's settings are, for messages: the dictionary entry, or the array element of the brief's form.</summary>
    internal string? SettingsPath { get; set; }

    /// <summary>The setting section to name in messages about this provider.</summary>
    public string SectionFor(string id) => SettingsPath ?? $"{OpenIdConnectProvidersOptions.SectionName}:Providers:{id}";

    public bool TryGetDefaultRole(out WorkspaceRole role) =>
        Enum.TryParse(DefaultRole, ignoreCase: true, out role) && !int.TryParse(DefaultRole, out _)
            && role is WorkspaceRole.Viewer or WorkspaceRole.Editor or WorkspaceRole.Admin;

    /// <summary>The allowed domains, lower case without a leading <c>@</c>; null when one is not a domain name.</summary>
    public IReadOnlyList<string>? NormalizedDomains()
    {
        var domains = new List<string>();
        foreach (var value in AllowedEmailDomains)
        {
            var domain = (value ?? string.Empty).Trim().TrimStart('@').TrimEnd('.').ToLowerInvariant();
            if (!DomainPattern().IsMatch(domain))
            {
                return null;
            }

            domains.Add(domain);
        }

        return domains;
    }

    /// <summary>
    /// SEC-04: whether a person with <paramref name="email"/> may sign in with this provider: always when no domains are
    /// listed; otherwise only with an address in a listed domain that the provider verified (unless verification is
    /// not required).
    /// </summary>
    public bool IsEmailAllowed(string? email, bool verified)
    {
        if (AllowedEmailDomains.Count == 0)
        {
            return true;
        }

        if (email is null || (RequireVerifiedEmail && !verified) || NormalizedDomains() is not { } domains)
        {
            return false;
        }

        var at = email.LastIndexOf('@');
        var domain = at < 0 ? string.Empty : email[(at + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
        return domain.Length > 0 && domains.Contains(domain, StringComparer.Ordinal);
    }

    [GeneratedRegex("^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z0-9-]{2,63}$")]
    private static partial Regex DomainPattern();
}

/// <summary>
/// SEC-04 (ADR 0036, amended): the external login key of an OpenID Connect provider's person is their issuer and their
/// subject together, <c>{issuer tag}:{sub}</c>, so that two issuers that use the same subject (a provider moved to
/// another realm or tenant under the same ID) can never reach the same account. The issuer tag is the first 16 hex
/// digits of the SHA-256 of the issuer exactly as the ID token gives it (<c>iss</c>), which keeps the key within the
/// 128 characters of <c>AspNetUserLogins.ProviderKey</c>; a subject too long to fit is replaced by its hash.
/// Logins made before v1.0 are keyed by the subject alone; they are given the new key the first time their owner
/// signs in or links the provider (the legacy key is the subject).
/// </summary>
public static partial class ExternalLoginKeys
{
    public const int MaxLength = 128;

    private const int TagLength = 16;

    /// <summary>The login key of <paramref name="subject"/> at <paramref name="issuer"/>.</summary>
    public static string For(string issuer, string subject)
    {
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        ArgumentException.ThrowIfNullOrEmpty(subject);
        var key = IssuerTag(issuer) + ":" + subject;
        return key.Length <= MaxLength
            ? key
            : IssuerTag(issuer) + ":#" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject)));
    }

    /// <summary>The issuer's part of the key: 16 lower-case hex digits.</summary>
    public static string IssuerTag(string issuer) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(issuer)))[..TagLength];

    /// <summary>
    /// Whether <paramref name="subject"/> could be a login stored before v1.0 (keyed by the subject alone). A subject
    /// shaped like a new key is never treated as one, so a provider's subject cannot reach another issuer's login.
    /// </summary>
    public static bool CanBeLegacyKey(string? subject) =>
        !string.IsNullOrEmpty(subject) && subject.Length <= MaxLength && !NewKeyPattern().IsMatch(subject);

    [GeneratedRegex("^[0-9a-f]{16}:")]
    private static partial Regex NewKeyPattern();
}
