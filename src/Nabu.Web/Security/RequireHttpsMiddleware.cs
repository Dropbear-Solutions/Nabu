using Microsoft.AspNetCore.HttpOverrides;
using Nabu.Infrastructure.Configuration;

namespace Nabu.Web.Security;

/// <summary>
/// SEC-10: TLS is required. When the trusted proxy reports that a visitor came over plain HTTP
/// (<c>X-Forwarded-Proto: http</c>), the request is redirected (308) to the same address on <c>PublicBaseUrl</c>,
/// which is https outside development. The target is built from <c>PublicBaseUrl</c>, never from the Host header.
/// Requests that did not come through a trusted proxy are left alone: the container is only reachable inside its
/// Docker network (health checks call it directly), and redirecting them would loop forever if the proxy's network
/// were not trusted.
/// NFR-09 (ADR 0073, ASVS 4.1.2): only pages are redirected. An API or token request that came over plain HTTP is
/// refused (400), so that a client sending its token unencrypted finds out rather than being quietly redirected.
/// </summary>
internal sealed class RequireHttpsMiddleware(RequestDelegate next, IPublicUrls urls)
{
    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var viaTrustedProxy = request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalProtoHeaderName);
        if (request.IsHttps || !viaTrustedProxy || urls.BaseUri.Scheme != Uri.UriSchemeHttps)
        {
            return next(context);
        }

        if (IsForClients(request.Path))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return context.Response.WriteAsJsonAsync(
                new { title = "HTTPS is required.", status = StatusCodes.Status400BadRequest, detail = "Call " + urls.BaseUri.GetLeftPart(UriPartial.Authority) + " over HTTPS." },
                options: null,
                contentType: "application/problem+json");
        }

        context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
        context.Response.Headers.Location = urls.Absolute(request.Path.ToUriComponent() + request.QueryString.ToUriComponent()).AbsoluteUri;
        return Task.CompletedTask;
    }

    /// <summary>The API and the token endpoints, which programs call rather than people open.</summary>
    private static bool IsForClients(PathString path) =>
        path.StartsWithSegments("/api")
        || path.StartsWithSegments(Accounts.OpenIdServer.TokenPath)
        || path.StartsWithSegments(Accounts.OpenIdServer.RevocationPath);
}
