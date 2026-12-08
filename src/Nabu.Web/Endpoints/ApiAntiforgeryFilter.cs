using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Localization;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SEC-14: the browser sends the sign-in cookie with every request, so an API call that changes something and is
/// authenticated by the cookie must also carry the antiforgery token (header <c>RequestVerificationToken</c>; the
/// layout puts it in a meta tag for jQuery). Calls with a bearer token carry no ambient credentials and skip it.
/// </summary>
internal sealed class ApiAntiforgeryFilter(IAntiforgery antiforgery, IStringLocalizer<SharedResource> l) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var http = context.HttpContext;
        var method = http.Request.Method;
        var safe = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);
        if (!safe && !Accounts.OpenIdServer.HasBearerToken(http.Request) && !await antiforgery.IsRequestValidAsync(http))
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: l["The request is missing a valid antiforgery token."],
                detail: l["Reload the page and try again."]);
        }

        return await next(context);
    }
}
