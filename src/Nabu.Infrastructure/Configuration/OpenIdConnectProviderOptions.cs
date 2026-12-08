using System.Text.RegularExpressions;

namespace Nabu.Infrastructure.Configuration;

/// <summary>
/// SEC-04 (ADR 0036): sign-in with OpenID Connect identity providers other than Microsoft (which is SEC-16), such as
/// Keycloak, Okta, Google or Authentik. Section <c>Authentication:OpenIdConnect</c>; each provider is keyed by a short
/// ID made of lower-case letters, digits and hyphens, used in its callback path and login records.
/// </summary>
public sealed partial class OpenIdConnectProvidersOptions
{
    public const string SectionName = "Authentication:OpenIdConnect";

    public Dictionary<string, OpenIdConnectProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The providers that are switched on, by ID, in a stable order.</summary>
    public IEnumerable<(string Id, OpenIdConnectProviderOptions Provider)> Enabled() =>
        Providers.Where(p => p.Value.Enabled).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => (p.Key.ToLowerInvariant(), p.Value));

    /// <summary>The authentication scheme, and <c>AspNetUserLogins.LoginProvider</c>, of a provider.</summary>
    public static string SchemeFor(string id) => "oidc-" + id.ToLowerInvariant();

    /// <summary>The provider ID of <paramref name="scheme"/>, or null when it is not a generic provider's scheme.</summary>
    public static string? IdOf(string? scheme) =>
        scheme is not null && scheme.StartsWith("oidc-", StringComparison.Ordinal) && IsValidId(scheme[5..]) ? scheme[5..] : null;

    /// <summary>The path the provider redirects back to after sign-in.</summary>
    public static string CallbackPathFor(string id) => "/signin-oidc-" + id.ToLowerInvariant();

    /// <summary>1 to 32 lower-case letters, digits and hyphens, starting with a letter.</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex IdPattern();
}

/// <summary>SEC-04: one OpenID Connect identity provider.</summary>
public sealed class OpenIdConnectProviderOptions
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
}
