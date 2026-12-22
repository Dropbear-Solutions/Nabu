using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.Web.HoneyTraps;

namespace Nabu.Web.Accounts;

/// <summary>SEC-08 (ADR 0037): the claims of a request made with a personal access token or a workspace API key.</summary>
public static class ApiTokenClaims
{
    /// <summary>The token's ID (never the token).</summary>
    public const string TokenId = "nabu:token_id";

    /// <summary><c>personal</c> or <c>key</c>.</summary>
    public const string Kind = "nabu:token_kind";

    /// <summary>The one workspace the token acts in, when it is limited to one (a key always is).</summary>
    public const string Workspace = "nabu:token_workspace";

    /// <summary>One claim for each scope the token has.</summary>
    public const string Scope = "nabu:scope";

    /// <summary>The token this request was made with; null for the sign-in cookie and the browser extension's tokens.</summary>
    public static Guid? FindApiTokenId(this ClaimsPrincipal principal) =>
        principal?.Identity?.AuthenticationType == ApiTokenAuthentication.Scheme && Guid.TryParse(principal.FindFirstValue(TokenId), out var id) ? id : null;

    /// <summary>
    /// Whether this request may do what <paramref name="scope"/> allows: always with the sign-in cookie or the browser
    /// extension's tokens, which scopes do not limit; with a personal access token or an API key, when it has the scope
    /// itself (ADR 0084: no scope stands in for another).
    /// </summary>
    public static bool HasApiScope(this ClaimsPrincipal principal, string scope) =>
        principal.FindApiTokenId() is null || principal.HasClaim(Scope, scope);
}

/// <summary>
/// SEC-08 (ADR 0037): authentication with personal access tokens and workspace API keys. The default policy scheme
/// (<see cref="OpenIdServer.PolicyScheme"/>) sends requests to <c>/api</c> whose bearer token starts with
/// <c>nabu_pat_</c> or <c>nabu_key_</c> here, so tokens never open pages. A valid token signs the request in as its
/// person, or as its key's service account; a token limited to one workspace (a key always is) makes the request see
/// that workspace's memberships only.
/// </summary>
internal static class ApiTokenAuthentication
{
    public const string Scheme = "ApiToken";

    public static IServiceCollection AddNabuApiTokens(this IServiceCollection services)
    {
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ApiTokenHandler>(Scheme, displayName: null, configureOptions: null);
        return services;
    }

    /// <summary>The value of the request's <c>Authorization: Bearer</c> header, or null.</summary>
    public static string? BearerValue(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
    }
}

/// <summary>SEC-08 (ADR 0037): validates a personal access token or an API key (see <see cref="ApiTokenService"/>).</summary>
internal sealed class ApiTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiTokenService tokens,
    NabuDbContext db,
    HoneyTrapRules rules,
    HoneyTrapVisits visits,
    HoneyTrapService traps) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Path.StartsWithSegments("/api") || ApiTokenAuthentication.BearerValue(Request) is not { } value)
        {
            return AuthenticateResult.NoResult();
        }

        // Never logged, and the reason for a refusal is logged by the service without it.
        if (await tokens.AuthenticateAsync(value, Context.RequestAborted) is not { } token)
        {
            if (rules.IsDecoyToken(value))
            {
                // SEC-20 (ADR 0091): only its start is told, as for any token. The answer is that of any token that does not work.
                await traps.TriggerAsync(visits.From(Context, HoneyTrapKind.DecoyToken, value[..ApiTokenSecret.PrefixLength] + "…"));
            }

            return AuthenticateResult.Fail("The API token is not valid.");
        }

        if (token.WorkspaceId is { } workspaceId)
        {
            db.LimitMembershipsTo(workspaceId);
        }

        var identity = new ClaimsIdentity(Scheme.Name, ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, token.UserId.ToString()));
        identity.AddClaim(new Claim(ClaimTypes.Name, token.DisplayName));
        identity.AddClaim(new Claim(NabuClaimTypes.DisplayName, token.DisplayName));
        identity.AddClaim(new Claim(NabuClaimTypes.Culture, token.Culture));
        identity.AddClaim(new Claim(NabuClaimTypes.TimeZone, token.TimeZone));
        identity.AddClaim(new Claim(ApiTokenClaims.TokenId, token.TokenId.ToString()));
        identity.AddClaim(new Claim(ApiTokenClaims.Kind, token.Kind == ApiTokenKind.WorkspaceKey ? "key" : "personal"));
        if (token.WorkspaceId is { } limit)
        {
            identity.AddClaim(new Claim(ApiTokenClaims.Workspace, limit.ToString()));
        }

        foreach (var scope in token.Scopes)
        {
            identity.AddClaim(new Claim(ApiTokenClaims.Scope, scope));
        }

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <summary>RFC 6750: 401 with the reason in <c>WWW-Authenticate</c>; the API's status code pages add Problem Details.</summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync();
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = result.Failure is null
            ? "Bearer"
            : "Bearer error=\"invalid_token\", error_description=\"The token is unknown, revoked or expired, or its account can no longer use it.\"";
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
