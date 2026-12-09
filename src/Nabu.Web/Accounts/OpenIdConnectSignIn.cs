using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Nabu.Infrastructure.Configuration;
using Nabu.Web.Security;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-04 (ADR 0036): one ASP.NET Core OpenID Connect scheme per provider in <c>Authentication:OpenIdConnect</c>, each
/// an external login of Identity, as Microsoft sign-in is (SEC-16): authorization code flow with PKCE, claims kept
/// with their own names, the redirect URI built from PublicBaseUrl, and the login key the provider's <c>sub</c>
/// (never the email address).
/// </summary>
internal static partial class OpenIdConnectSignIn
{
    public static IServiceCollection AddNabuOpenIdConnectProviders(this IServiceCollection services, IConfiguration configuration)
    {
        // Both forms: Authentication:OpenIdConnect:Providers:{id} and the brief's Authentication:OidcProviders array.
        var section = configuration.GetSection(OpenIdConnectProvidersOptions.SectionName);
        services.AddOptions<OpenIdConnectProvidersOptions>().Bind(section).PostConfigure(options => options.AddArrayForm(configuration)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<OpenIdConnectProvidersOptions>, OpenIdConnectProvidersValidator>();
        services.AddScoped<ExternalAccountService>();

        // Schemes are registered only for valid, enabled providers: the validator reports the others at start.
        var settings = OpenIdConnectProvidersOptions.Read(configuration);
        foreach (var (id, provider) in settings.Enabled().Where(p => OpenIdConnectProvidersOptions.IsValidId(p.Id) && OpenIdConnectProvidersValidator.Problems(p.Id, p.Provider).Count == 0))
        {
            var scheme = OpenIdConnectProvidersOptions.SchemeFor(id);
            var callbackPath = OpenIdConnectProvidersOptions.CallbackPathFor(id);
            services.AddAuthentication().AddOpenIdConnect(scheme, provider.DisplayName, options =>
            {
                options.Authority = provider.Authority;
                options.ClientId = provider.ClientId;
                options.ClientSecret = string.IsNullOrEmpty(provider.ClientSecret) ? null : provider.ClientSecret;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.SaveTokens = false;
                options.CallbackPath = callbackPath;
                options.SignInScheme = IdentityConstants.ExternalScheme;
                AccountSetup.NameProviderCookies(options);
                options.RequireHttpsMetadata = provider.RequireHttpsMetadata;
                options.MapInboundClaims = false;
                options.GetClaimsFromUserInfoEndpoint = true;
                options.ClaimActions.MapUniqueJsonKey("email_verified", "email_verified");
                options.TokenValidationParameters.NameClaimType = "name";
                options.Scope.Clear();
                foreach (var scope in provider.Scopes.Append("openid").Distinct(StringComparer.Ordinal))
                {
                    options.Scope.Add(scope);
                }

                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    // DEP-18: every absolute URL comes from PublicBaseUrl, never from the request's Host header.
                    context.ProtocolMessage.RedirectUri = context.HttpContext.RequestServices.GetRequiredService<IPublicUrls>().Absolute(callbackPath).AbsoluteUri;
                    return Task.CompletedTask;
                };
                options.Events.OnTokenValidated = context =>
                {
                    // Identity's external login key is the NameIdentifier claim: make it the provider's issuer and
                    // subject together (ExternalLoginKeys), so two issuers with the same subject never meet. The
                    // issuer is the ID token's, which the handler has checked against the provider's metadata.
                    if (context.Principal?.Identity is ClaimsIdentity identity
                        && identity.FindFirst("sub") is { Value.Length: > 0 } subject
                        && (identity.FindFirst("iss")?.Value ?? subject.Issuer) is { Length: > 0 } issuer
                        && issuer != ClaimsIdentity.DefaultIssuer)
                    {
                        foreach (var claim in identity.FindAll(ClaimTypes.NameIdentifier).ToList())
                        {
                            identity.RemoveClaim(claim);
                        }

                        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, ExternalLoginKeys.For(issuer, subject.Value)));
                    }
                    else
                    {
                        context.Fail("The provider's ID token had no subject or issuer.");
                    }

                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OpenIdConnectSignIn));
                    LogRemoteFailure(logger, id, context.Failure?.Message ?? "unknown error");
                    context.Response.Redirect("/Account/Login?error=" + id);
                    context.HandleResponse();
                    return Task.CompletedTask;
                };
            });

            // The sign-in button posts to Nabu, which redirects to the provider: CSP form-action must allow that origin.
            var origin = new Uri(provider.Authority).GetLeftPart(UriPartial.Authority);
            services.Configure<ContentSecurityPolicyOptions>(csp => csp.FormAction.Add(origin));
        }

        return services;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in with provider {Provider} did not complete: {Reason}")]
    private static partial void LogRemoteFailure(ILogger logger, string provider, string reason);
}

/// <summary>SEC-04: provider settings that would stop sign-in from working are reported at start-up, naming the setting.</summary>
internal sealed class OpenIdConnectProvidersValidator : IValidateOptions<OpenIdConnectProvidersOptions>
{
    public ValidateOptionsResult Validate(string? name, OpenIdConnectProvidersOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>(options.ArrayProblems);
        foreach (var (key, provider) in options.Providers.Where(p => p.Value.Enabled))
        {
            if (!OpenIdConnectProvidersOptions.IsValidId(key.ToLowerInvariant()))
            {
                failures.Add($"{provider.SectionFor(key)}: a provider's name must be 1 to 32 lower-case letters, digits and hyphens, starting with a letter.");
                continue;
            }

            failures.AddRange(Problems(key.ToLowerInvariant(), provider));
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    public static IReadOnlyList<string> Problems(string id, OpenIdConnectProviderOptions provider)
    {
        var section = provider.SectionFor(id);
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(provider.DisplayName))
        {
            problems.Add($"{section}:DisplayName is empty: it is the name on the sign-in button.");
        }

        if (!Uri.TryCreate(provider.Authority, UriKind.Absolute, out var authority)
            || (authority.Scheme != Uri.UriSchemeHttps && !(authority.Scheme == Uri.UriSchemeHttp && !provider.RequireHttpsMetadata)))
        {
            problems.Add($"{section}:Authority must be the provider's https issuer URL, such as https://sso.example.com/realms/acme.");
        }

        if (string.IsNullOrWhiteSpace(provider.ClientId))
        {
            problems.Add($"{section}:ClientId is empty: copy it from the client (application) registered at the provider.");
        }

        if (!provider.Scopes.Contains("email", StringComparer.Ordinal))
        {
            problems.Add($"{section}:Scopes must include \"email\": an invitation is matched by the email address the provider gives.");
        }

        if (provider.NormalizedDomains() is null)
        {
            problems.Add($"{section}:AllowedEmailDomains must list domain names only, such as example.com.");
        }

        if (!provider.TryGetDefaultRole(out _))
        {
            problems.Add($"{section}:DefaultRole is '{provider.DefaultRole}'; use Viewer, Editor or Admin.");
        }

        // Without a domain list, anyone who can make an account at the provider (Google, for one) would join a workspace.
        if (provider.AutoProvisionUsers && provider.AllowedEmailDomains.Count == 0)
        {
            problems.Add($"{section}:AutoProvisionUsers is true, so {section}:AllowedEmailDomains must list the domains whose people may join, such as example.com.");
        }

        return problems;
    }
}

/// <summary>
/// SEC-04: what Nabu uses from a provider's sign-in: the login key (the provider's issuer and subject,
/// <see cref="ExternalLoginKeys"/>), the email address and whether the provider verified it, and the name.
/// <see cref="Subject"/> is the key of a login made before v1.0, when the key was the subject alone.
/// </summary>
public sealed record ExternalIdentity(string ProviderId, string ProviderName, string ProviderKey, string? Email, bool EmailVerified, string? DisplayName, string? Subject = null)
{
    public string Scheme => OpenIdConnectProvidersOptions.SchemeFor(ProviderId);

    /// <summary>The key a login of this person made before v1.0 has, or null when there can be none.</summary>
    public string? LegacyKey => ExternalLoginKeys.CanBeLegacyKey(Subject) && Subject != ProviderKey ? Subject : null;

    public static ExternalIdentity? TryRead(ExternalLoginInfo? info, string providerName)
    {
        if (info is null || OpenIdConnectProvidersOptions.IdOf(info.LoginProvider) is not { } id || string.IsNullOrEmpty(info.ProviderKey))
        {
            return null;
        }

        var principal = info.Principal;
        var email = principal.FindFirstValue("email") ?? principal.FindFirstValue(ClaimTypes.Email);
        var verified = string.Equals(principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase);
        var name = principal.FindFirstValue("name") ?? principal.FindFirstValue(ClaimTypes.Name) ?? principal.FindFirstValue("preferred_username");
        return new ExternalIdentity(
            id,
            providerName,
            info.ProviderKey,
            System.Net.Mail.MailAddress.TryCreate(email?.Trim(), out var address) && address.Address.Length <= 256 ? address.Address : null,
            verified,
            string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            principal.FindFirstValue("sub"));
    }
}
