using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nabu.Infrastructure.Configuration;
using Nabu.Web.Security;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Nabu.Web.Accounts;

/// <summary>Settings for the browser extension's sign-in (SEC-09), from <c>Authentication:Extension</c>.</summary>
public sealed class ExtensionClientOptions
{
    public const string SectionName = "Authentication:Extension";

    /// <summary>
    /// The exact redirect URIs the extension may use, such as <c>https://{extension-id}.chromiumapp.org/</c>. Codes are
    /// only ever sent to these, so no other extension or site can complete a sign-in.
    /// </summary>
    public List<string> RedirectUris { get; set; } = [];
}

/// <summary>
/// SEC-09: an OpenID Connect server (OpenIddict) for the browser extension and API callers. The extension signs in
/// with the authorization code flow and PKCE: it opens <c>/connect/authorize</c>, the person signs in on the normal
/// web login page (password or "Sign in with Microsoft"), and the extension exchanges the code for tokens. It never
/// sees a password. API requests with <c>Authorization: Bearer</c> are validated by OpenIddict; everything else uses
/// the Identity cookie.
/// </summary>
internal static class OpenIdServer
{
    public const string ExtensionClientId = "nabu-extension";
    public const string ApiScope = "nabu.api";
    public const string ApiAudience = "nabu-api";

    public const string AuthorizationPath = "/connect/authorize";
    public const string TokenPath = "/connect/token";
    public const string RevocationPath = "/connect/revoke";

    /// <summary>The default scheme: bearer tokens on <c>/api</c>, the Identity cookie everywhere else.</summary>
    public const string PolicyScheme = "Nabu";

    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromMinutes(15);
    /// <summary>The default; <c>Identity:Sessions:IdleTimeout</c> replaces it (NFR-09, ADR 0073).</summary>
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(14);

    public static IServiceCollection AddNabuOpenIdServer(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ExtensionClientOptions>().Bind(configuration.GetSection(ExtensionClientOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ExtensionClientOptions>, ExtensionClientOptionsValidator>();
        services.AddSingleton<OpenIdKeyRing>();
        services.AddSingleton<IConfigureOptions<OpenIddictServerOptions>, OpenIdServerOptionsSetup>();

        // Signing in on the login page redirects through /connect/authorize to the extension. Browsers check CSP
        // form-action on every redirect after a form post, so the extension's redirect origins must be allowed.
        services.AddOptions<ContentSecurityPolicyOptions>().Configure<IOptions<ExtensionClientOptions>>((csp, extension) =>
        {
            foreach (var origin in extension.Value.RedirectUris
                .Where(ExtensionClientOptionsValidator.IsAllowed)
                .Select(uri => new Uri(uri).GetLeftPart(UriPartial.Authority))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                csp.FormAction.Add(origin);
            }
        });

        services.AddOpenIddict()
            .AddServer(options =>
            {
                options.SetAuthorizationEndpointUris(AuthorizationPath.TrimStart('/'))
                    .SetTokenEndpointUris(TokenPath.TrimStart('/'))
                    .SetRevocationEndpointUris(RevocationPath.TrimStart('/'));
                options.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow();
                options.RequireProofKeyForCodeExchange();
                options.RegisterScopes(Scopes.OpenId, Scopes.Email, Scopes.Profile, Scopes.OfflineAccess, ApiScope);
                options.RegisterAudiences(ApiAudience);
                options.SetAccessTokenLifetime(AccessTokenLifetime);
                options.SetRefreshTokenLifetime(RefreshTokenLifetime);
                options.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .EnableStatusCodePagesIntegration();
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                options.UseAspNetCore();
                options.AddAudiences(ApiAudience);

                // Revoking an authorization stops its access tokens straight away, not only at expiry.
                options.EnableAuthorizationEntryValidation();
            });

        services.AddAuthentication(options =>
            {
                options.DefaultScheme = PolicyScheme;
                options.DefaultChallengeScheme = PolicyScheme;
                options.DefaultForbidScheme = PolicyScheme;
            })
            .AddPolicyScheme(PolicyScheme, "Nabu", options => options.ForwardDefaultSelector = SelectScheme);
        return services;
    }

    /// <summary>Creates or updates the extension's client registration from configuration.</summary>
    public static async Task InitializeAsync(IServiceProvider services, ILogger logger, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<OpenIdKeyRing>().InitializeAsync(services, cancellationToken);

        await using var scope = services.CreateAsyncScope();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var settings = scope.ServiceProvider.GetRequiredService<IOptions<ExtensionClientOptions>>().Value;

        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = ExtensionClientId,
            ClientType = ClientTypes.Public,
            ConsentType = ConsentTypes.Implicit,
            DisplayName = "Nabu browser extension",
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Scopes.Email,
                Permissions.Scopes.Profile,
                Permissions.Prefixes.Scope + ApiScope,
            },
            Requirements = { Requirements.Features.ProofKeyForCodeExchange },
        };
        foreach (var uri in settings.RedirectUris)
        {
            descriptor.RedirectUris.Add(new Uri(uri, UriKind.Absolute));
        }

        var existing = await applications.FindByClientIdAsync(ExtensionClientId, cancellationToken);
        if (existing is null)
        {
            await applications.CreateAsync(descriptor, cancellationToken);
        }
        else
        {
            await applications.UpdateAsync(existing, descriptor, cancellationToken);
        }

        if (settings.RedirectUris.Count == 0)
        {
            logger.LogWarning(
                "No browser extension redirect URIs are configured (Authentication:Extension:RedirectUris), so the "
                + "extension cannot sign in yet. Its options page shows the redirect URI to add.");
        }
    }

    /// <summary>True for an API request authenticated (or attempting to be) with a bearer token instead of the cookie.</summary>
    public static bool HasBearerToken(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Path.StartsWithSegments("/api")
            && request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The Identity cookie, unless an <c>/api</c> request carries a bearer token: a personal access token or a workspace
    /// API key (SEC-08, ADR 0037) by its prefix, otherwise the browser extension's OpenIddict access token.
    /// </summary>
    private static string SelectScheme(HttpContext context) =>
        !HasBearerToken(context.Request) ? IdentityConstants.ApplicationScheme
        : Infrastructure.Identity.ApiTokenSecret.HasTokenPrefix(ApiTokenAuthentication.BearerValue(context.Request)) ? ApiTokenAuthentication.Scheme
        : OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
}

/// <summary>Issuer and keys come from PublicBaseUrl and the stored key ring, not from the request (DEP-18).</summary>
internal sealed class OpenIdServerOptionsSetup(IPublicUrls urls, OpenIdKeyRing keys) : IConfigureOptions<OpenIddictServerOptions>
{
    public void Configure(OpenIddictServerOptions options)
    {
        options.Issuer = urls.BaseUri;

        // PKCE with SHA-256 only: "plain" would let anyone who sees the authorization request redeem the code.
        options.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain);
        options.SigningCredentials.Add(new SigningCredentials(keys.SigningKey, SecurityAlgorithms.RsaSha256));
        options.EncryptionCredentials.Add(new EncryptingCredentials(keys.EncryptionKey, SecurityAlgorithms.Aes256KW, SecurityAlgorithms.Aes256CbcHmacSha512));
    }
}

/// <summary>Redirect URIs must be absolute https URLs (or http on the loopback address, for development).</summary>
internal sealed class ExtensionClientOptionsValidator : IValidateOptions<ExtensionClientOptions>
{
    public ValidateOptionsResult Validate(string? name, ExtensionClientOptions options)
    {
        var failures = new List<string>();
        foreach (var value in options.RedirectUris)
        {
            if (!IsAllowed(value))
            {
                failures.Add($"{ExtensionClientOptions.SectionName}:RedirectUris contains '{value}': use an absolute https URL with no fragment, such as https://<extension-id>.chromiumapp.org/.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    public static bool IsAllowed(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.Fragment)
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri.Host)));

    private static bool IsLoopback(string host) =>
        host == "localhost" || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
}
