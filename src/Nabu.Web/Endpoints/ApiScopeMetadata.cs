using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SEC-08 (ADR 0037): endpoint metadata naming the scope a personal access token or an API key needs to call an API
/// endpoint. <see cref="Scope"/> is null for an endpoint any token may call (who am I, the server's version). Every
/// endpoint under <c>/api</c> declares one (ApiScopeTests enumerate them); a token calling an endpoint that declares
/// none is refused.
/// </summary>
public sealed class ApiScopeMetadata(string? scope)
{
    public string? Scope { get; } = scope;
}

public static class ApiScopeEndpointExtensions
{
    /// <summary>Tokens need <paramref name="scope"/> to call these endpoints (the most specific declaration wins).</summary>
    public static TBuilder RequireApiScope<TBuilder>(this TBuilder builder, string scope)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!ApiScopes.IsKnown(scope))
        {
            throw new ArgumentException($"'{scope}' is not an API scope.", nameof(scope));
        }

        return builder.WithMetadata(new ApiScopeMetadata(scope));
    }

    /// <summary>Any token may call these endpoints, whatever its scopes.</summary>
    public static TBuilder AllowAnyApiScope<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new ApiScopeMetadata(null));
    }

    /// <summary>
    /// 403 for a token without <paramref name="scope"/>, for an endpoint that needs another scope for part of what it
    /// does (sharing in bulk, making a folder Restricted). Null when the request may go on.
    /// </summary>
    internal static ProblemHttpResult? InsufficientScope(HttpContext context, string scope, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(l);
        if (context.User.HasApiScope(scope))
        {
            return null;
        }

        context.Response.Headers.WWWAuthenticate = $"Bearer error=\"insufficient_scope\", scope=\"{scope}\"";
        return TypedResults.Problem(
            title: l["This token does not have the {0} scope this needs.", scope],
            detail: l["Make a token with that scope, or ask an admin for an API key that has it."],
            statusCode: StatusCodes.Status403Forbidden);
    }
}

/// <summary>
/// SEC-08 (ADR 0037): refuses (403) a request made with a personal access token or an API key when the endpoint needs a
/// scope the token does not have, or declares none. Runs after authentication and the rate limits and before
/// authorisation, so a missing scope is refused the same way whatever the request names. Requests signed in with the
/// cookie or the browser extension's tokens pass untouched.
/// </summary>
internal sealed partial class ApiScopeMiddleware(RequestDelegate next, ILogger<ApiScopeMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, IStringLocalizer<SharedResource> l)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.User.FindApiTokenId() is { } tokenId && context.GetEndpoint() is { } endpoint)
        {
            var declared = endpoint.Metadata.GetMetadata<ApiScopeMetadata>();
            if (declared is null)
            {
                LogUndeclared(context.Request.Path, tokenId);
                await TypedResults.Problem(title: l["Tokens cannot use this endpoint."], statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
                return;
            }

            if (declared.Scope is { } scope && ApiScopeEndpointExtensions.InsufficientScope(context, scope, l) is { } refusal)
            {
                await refusal.ExecuteAsync(context);
                return;
            }
        }

        await next(context);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "API token {TokenId} refused at {Path}: the endpoint declares no API scope")]
    private partial void LogUndeclared(PathString path, Guid tokenId);
}
