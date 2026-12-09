using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nabu.Core.Features;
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
/// <para>
/// DSK-06 (ADR 0068): while <c>Features:DesktopUpload</c> is on, the Windows desktop recorder is a second public client,
/// <see cref="DesktopClientId"/>, with the same flow, scopes and session limits. It is a native app (RFC 8252): it opens
/// the sign-in in the system browser and receives the code on a loopback address, <c>http://127.0.0.1:{port}/</c>, on a
/// port it chooses each time; the registration has no port, which OpenIddict reads as "any port" for loopback addresses.
/// </para>
/// </summary>
internal static class OpenIdServer
{
    public const string ExtensionClientId = "nabu-extension";

    /// <summary>DSK-06: the Windows desktop recorder's client, registered only while <c>Features:DesktopUpload</c> is on.</summary>
    public const string DesktopClientId = "nabu-desktop";

    /// <summary>
    /// DSK-06 (RFC 8252, section 7.3): the desktop recorder's redirect URI, without a port: the recorder listens on a port
    /// it picks on the loopback address, and OpenIddict accepts any port for a loopback URI registered without one.
    /// </summary>
    public const string DesktopRedirectUri = "http://127.0.0.1/";

    /// <summary>
    /// DSK-06: the form-action source for the desktop recorder's loopback redirect (any port), since browsers check
    /// form-action on the redirects that follow the login form.
    /// </summary>
    public const string DesktopFormAction = "http://127.0.0.1:*";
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
        services.AddOptions<ContentSecurityPolicyOptions>().Configure<IFeatureFlags>((csp, features) =>
        {
            if (features.IsEnabled(Feature.DesktopUpload))
            {
                csp.FormAction.Add(DesktopFormAction);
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

    /// <summary>
    /// Creates or updates the extension's client registration from configuration, and the desktop recorder's while
    /// <c>Features:DesktopUpload</c> is on (DSK-06). With the feature off, a desktop registration left from before is
    /// deleted, with its authorizations and tokens, so no recorder stays signed in.
    /// </summary>
    public static async Task InitializeAsync(IServiceProvider services, ILogger logger, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<OpenIdKeyRing>().InitializeAsync(services, cancellationToken);

        await using var scope = services.CreateAsyncScope();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var settings = scope.ServiceProvider.GetRequiredService<IOptions<ExtensionClientOptions>>().Value;

        var descriptor = NativeClient(ExtensionClientId, "Nabu browser extension");
        foreach (var uri in settings.RedirectUris)
        {
            descriptor.RedirectUris.Add(new Uri(uri, UriKind.Absolute));
        }

        await SaveAsync(applications, descriptor, cancellationToken);

        var desktop = await applications.FindByClientIdAsync(DesktopClientId, cancellationToken);
        if (services.GetRequiredService<IFeatureFlags>().IsEnabled(Feature.DesktopUpload))
        {
            // RFC 8252 section 7.3: for a native application, OpenIddict matches a loopback redirect URI on any port.
            var recorder = NativeClient(DesktopClientId, "Nabu desktop recorder");
            recorder.ApplicationType = ApplicationTypes.Native;
            recorder.RedirectUris.Add(new Uri(DesktopRedirectUri, UriKind.Absolute));
            await SaveAsync(applications, recorder, cancellationToken);
        }
        else if (desktop is not null)
        {
            await applications.DeleteAsync(desktop, cancellationToken);
            logger.LogInformation("Features:DesktopUpload is off: the desktop recorder's sign-in client was removed.");
        }

        if (settings.RedirectUris.Count == 0)
        {
            logger.LogWarning(
                "No browser extension redirect URIs are configured (Authentication:Extension:RedirectUris), so the "
                + "extension cannot sign in yet. Its options page shows the redirect URI to add.");
        }
    }

    /// <summary>
    /// SEC-09, DSK-06: a first-party public client (a browser extension or a desktop app): the authorization code flow with
    /// PKCE and refresh tokens, consent implicit because codes only ever go to its fixed redirect URIs, and the API scope.
    /// </summary>
    private static OpenIddictApplicationDescriptor NativeClient(string clientId, string displayName) => new()
    {
        ClientId = clientId,
        ClientType = ClientTypes.Public,
        ConsentType = ConsentTypes.Implicit,
        DisplayName = displayName,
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

    private static async Task SaveAsync(IOpenIddictApplicationManager applications, OpenIddictApplicationDescriptor descriptor, CancellationToken cancellationToken)
    {
        var existing = await applications.FindByClientIdAsync(descriptor.ClientId!, cancellationToken);
        if (existing is null)
        {
            await applications.CreateAsync(descriptor, cancellationToken);
        }
        else
        {
            await applications.UpdateAsync(existing, descriptor, cancellationToken);
        }
    }

    /// <summary>
    /// DSK-06: whether a request comes from a client the server takes now: the desktop recorder only while
    /// <c>Features:DesktopUpload</c> is on, also for its refresh tokens.
    /// </summary>
    public static bool IsClientEnabled(string? clientId, IFeatureFlags features)
    {
        ArgumentNullException.ThrowIfNull(features);
        return !string.Equals(clientId, DesktopClientId, StringComparison.Ordinal) || features.IsEnabled(Feature.DesktopUpload);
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
