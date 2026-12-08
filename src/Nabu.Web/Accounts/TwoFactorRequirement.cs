using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Localization;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-03 (ADR 0036, gap report C13): a workspace, or the whole server (<c>Authentication:LocalAccounts:Require2fa</c>),
/// can require two-factor sign-in of everyone who signs in with a password. Until such a person has set it up, the
/// authorisation handlers refuse that workspace's pages, guides, recordings and API with <see cref="FailureReason"/>;
/// a page then sends them to set it up and come back, and the API answers 403 with the problem code
/// <see cref="ProblemCode"/>. Their other workspaces stay open, and so does everything about their own account.
/// </summary>
internal static class TwoFactorRequirement
{
    public const string FailureReason = "two-factor-required";

    /// <summary>The <c>code</c> of the 403 Problem Details the API answers with.</summary>
    public const string ProblemCode = "two_factor_required";

    public const string SetUpPage = "/Account/TwoFactor";

    /// <summary>Refuses the requirement being checked, saying why.</summary>
    public static void Fail(AuthorizationHandlerContext context, IAuthorizationHandler handler)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Fail(new AuthorizationFailureReason(handler, FailureReason));
    }

    public static bool IsReasonFor(PolicyAuthorizationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Forbidden && result.AuthorizationFailure?.FailureReasons.Any(r => r.Message == FailureReason) == true;
    }

    /// <summary>The set-up page, coming back to this page afterwards (a form's page, without its handler, after a post).</summary>
    public static string SetUpUrl(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var back = (request.PathBase + request.Path).ToString();
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        {
            back += request.QueryString.ToString();
        }

        return request.PathBase + SetUpPage + "?returnUrl=" + Uri.EscapeDataString(back);
    }

    /// <summary>Pages go to the set-up page; the API answers 403 with Problem Details that say what to do.</summary>
    public static async Task RespondAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.Redirect(SetUpUrl(context.Request));
            return;
        }

        var l = context.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.RequestServices.GetRequiredService<IProblemDetailsService>().TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails =
            {
                Status = StatusCodes.Status403Forbidden,
                Title = l["Set up two-factor sign-in first"],
                Detail = l["This workspace requires two-factor sign-in of everyone who signs in with a password. Set it up under Profile, Two-factor sign-in, then try again."],
                Extensions = { ["code"] = ProblemCode },
            },
        });
    }
}
