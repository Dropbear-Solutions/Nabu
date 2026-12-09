using System.Security.Claims;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nabu.Core.Features;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SEC-09: the authorization and token endpoints of the OpenID Connect server. OpenIddict validates each request
/// (client, redirect URI, PKCE, scopes) before these handlers run; they decide who is signed in and what goes in
/// the tokens.
/// </summary>
internal static class ConnectEndpoints
{
    public static IEndpointRouteBuilder MapConnectEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods(OpenIdServer.AuthorizationPath, [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync)
            .AllowAnonymous()
            .DisableAntiforgery()
            .ExcludeFromDescription();
        app.MapPost(OpenIdServer.TokenPath, ExchangeAsync)
            .AllowAnonymous()
            .DisableAntiforgery()
            .ExcludeFromDescription();
        return app;
    }

    private static async Task<IResult> AuthorizeAsync(
        HttpContext context,
        UserManager<NabuUser> users,
        SignInManager<NabuUser> signIn,
        IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations,
        IOptions<IdentityOptions> identityOptions,
        IFeatureFlags features,
        TimeProvider time)
    {
        var request = context.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");
        var cancellationToken = context.RequestAborted;

        // DSK-06: the desktop recorder signs in only while Features:DesktopUpload is on.
        if (!OpenIdServer.IsClientEnabled(request.ClientId, features))
        {
            return Error(Errors.UnauthorizedClient, "This server does not take sign-ins from the desktop recorder.");
        }

        // The person signs in on the normal web login page (password or Microsoft), which then returns here.
        var cookie = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        var user = cookie.Succeeded ? await users.GetUserAsync(cookie.Principal) : null;
        if (user is null)
        {
            if (cookie.Succeeded)
            {
                // A cookie for an account that no longer exists: drop it, or the login page would send the person
                // straight back here.
                await context.SignOutAsync(IdentityConstants.ApplicationScheme);
            }

            if (request.HasPromptValue(PromptValues.None))
            {
                return Error(Errors.LoginRequired, "The user is not signed in.");
            }

            var parameters = context.Request.HasFormContentType ? [.. context.Request.Form] : context.Request.Query.ToList();
            var returnUrl = context.Request.PathBase + context.Request.Path + QueryString.Create(parameters);
            return Results.Challenge(new AuthenticationProperties { RedirectUri = returnUrl }, [IdentityConstants.ApplicationScheme]);
        }

        if (!await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user))
        {
            return Error(Errors.AccessDenied, "This account can't sign in.");
        }

        var application = await applications.FindByClientIdAsync(request.ClientId!, cancellationToken)
            ?? throw new InvalidOperationException("The client application cannot be found.");
        var applicationId = await applications.GetIdAsync(application, cancellationToken);
        var userId = await users.GetUserIdAsync(user);
        var scopes = request.GetScopes();

        var identity = await CreateIdentityAsync(user, users, identityOptions.Value);
        identity.SetClaim(SignInTime.ClaimType, SignInTime.ToClaim(time.GetUtcNow())); // the extension's sign-in begins
        identity.SetScopes(scopes);
        if (scopes.Contains(OpenIdServer.ApiScope))
        {
            identity.SetAudiences(OpenIdServer.ApiAudience);
        }

        // The extension is a first-party client with fixed redirect URIs, so consent is implicit. One permanent
        // authorization per person and scope set lets tokens be revoked together.
        var existing = await authorizations.FindAsync(userId, applicationId, Statuses.Valid, AuthorizationTypes.Permanent, scopes, cancellationToken)
            .FirstOrDefaultAsync(cancellationToken);
        var authorization = existing ?? await authorizations.CreateAsync(
            new ClaimsPrincipal(identity), userId, applicationId!, AuthorizationTypes.Permanent, scopes, cancellationToken);
        identity.SetAuthorizationId(await authorizations.GetIdAsync(authorization, cancellationToken));
        identity.SetDestinations(GetDestinations);

        return Results.SignIn(new ClaimsPrincipal(identity), properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static async Task<IResult> ExchangeAsync(
        HttpContext context,
        UserManager<NabuUser> users,
        SignInManager<NabuUser> signIn,
        IOptions<IdentityOptions> identityOptions,
        IOptions<SignInSessionOptions> sessions,
        IFeatureFlags features,
        TimeProvider time)
    {
        var request = context.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");
        if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType())
        {
            return Error(Errors.UnsupportedGrantType, "The grant type is not supported.");
        }

        if (!OpenIdServer.IsClientEnabled(request.ClientId, features))
        {
            return Error(Errors.InvalidGrant, "This server does not take sign-ins from the desktop recorder.");
        }

        // The principal stored in the code or refresh token, already validated by OpenIddict.
        var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var principal = result.Principal ?? throw new InvalidOperationException("The token principal cannot be retrieved.");
        var user = await users.FindByIdAsync(principal.GetClaim(Claims.Subject) ?? string.Empty);

        // A password change, an unlinked login, a disabled or locked account all end the extension's session too.
        var stampType = identityOptions.Value.ClaimsIdentity.SecurityStampClaimType;
        if (user is null
            || !await signIn.CanSignInAsync(user)
            || await users.IsLockedOutAsync(user)
            || !string.Equals(principal.GetClaim(stampType), await users.GetSecurityStampAsync(user), StringComparison.Ordinal))
        {
            return Error(Errors.InvalidGrant, "The sign-in is no longer valid. Sign in again.");
        }

        // NFR-09 (ADR 0073, ASVS 10.4.8): however often its refresh token is used, the extension's sign-in ends
        // Identity:Sessions:AbsoluteLifetime after it began. Tokens from before v1.0 count from their next use.
        var now = time.GetUtcNow();
        var signedIn = SignInTime.FromClaim(principal.GetClaim(SignInTime.ClaimType)) ?? now;
        if (now - signedIn > sessions.Value.AbsoluteLifetime)
        {
            return Error(Errors.InvalidGrant, "The sign-in has expired. Sign in again.");
        }

        var identity = await CreateIdentityAsync(user, users, identityOptions.Value);
        identity.SetClaim(SignInTime.ClaimType, SignInTime.ToClaim(signedIn));
        identity.SetScopes(principal.GetScopes())
            .SetAudiences(principal.GetAudiences())
            .SetAuthorizationId(principal.GetAuthorizationId());
        identity.SetDestinations(GetDestinations);
        return Results.SignIn(new ClaimsPrincipal(identity), properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static async Task<ClaimsIdentity> CreateIdentityAsync(NabuUser user, UserManager<NabuUser> users, IdentityOptions options)
    {
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, await users.GetUserIdAsync(user))
            .SetClaim(Claims.Email, await users.GetEmailAsync(user))
            .SetClaim(Claims.Name, user.DisplayName);

        // Kept only inside the (encrypted) code and refresh token, never in an access or identity token.
        if (users.SupportsUserSecurityStamp)
        {
            identity.SetClaim(options.ClaimsIdentity.SecurityStampClaimType, await users.GetSecurityStampAsync(user));
        }

        return identity;
    }

    private static IEnumerable<string> GetDestinations(Claim claim) => claim.Type switch
    {
        Claims.Name when claim.Subject?.HasScope(Scopes.Profile) == true => [Destinations.AccessToken, Destinations.IdentityToken],
        Claims.Email when claim.Subject?.HasScope(Scopes.Email) == true => [Destinations.AccessToken, Destinations.IdentityToken],

        // The subject is always included; everything else stays out of the tokens the client can read.
        _ => [],
    };

    private static IResult Error(string error, string description) => Results.Forbid(
        new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
        }),
        [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);

    private static async ValueTask<T?> FirstOrDefaultAsync<T>(this IAsyncEnumerable<T> source, CancellationToken cancellationToken)
    {
        await foreach (var item in source.WithCancellation(cancellationToken))
        {
            return item;
        }

        return default;
    }
}
