using Microsoft.Extensions.Localization;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Guides;
using Nabu.Web.Accounts;
using Nabu.Web.Guides;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SHR-10 (ADR 0080): what the viewer's Print button opens: the guide laid out by the print view its PDF is made from
/// (<see cref="GuidePrintView"/>), for the person reading it, by the viewer's rules: the signed-in viewer's
/// permission, or the share link's (with its password, expiry and sign-in), and COL-04's published version for readers.
/// Its images come from the reader's own image addresses, which check access on every request. The page loads only
/// its own style, its images and one script of this server, which prints it when opened with <c>auto=1</c>. Without
/// the button, the browser's own print still prints the viewer itself (<c>@media print</c>).
/// </summary>
internal static class GuidePrintEndpoints
{
    /// <summary>The script that prints the view once its images have loaded.</summary>
    public const string Script = "/js/print-view.js";

    public static IEndpointRouteBuilder MapGuidePrintEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/guides/{guideId:guid}/print", PrintAsync)
            .RequireAuthorization(Policies.GuideView)
            .WithMetadata(new HoneyTraps.OpensItemAttribute()) // SEC-20
            .ExcludeFromDescription();
        app.MapGet("/s/{token}/print", SharedPrintAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.ShareLink)
            .ExcludeFromDescription();
        return app;
    }

    /// <summary>The address of the signed-in viewer's print view, which prints itself.</summary>
    public static string PrintPath(Guid guideId) => $"/guides/{guideId}/print?auto=1";

    /// <summary>The address of a share link's print view (for its page and its embed), which prints itself.</summary>
    public static string SharedPrintPath(string token) => $"/s/{Uri.EscapeDataString(token)}/print?auto=1";

    private static async Task<IResult> PrintAsync(
        HttpContext context,
        GuideReaders readers,
        GuidePrintDocuments documents,
        IStringLocalizer<SharedResource> l,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var guide = access.Guide;

        // COL-04: as the viewer shows it: readers of a guide that needs approvals get its published version, or nothing.
        if (await readers.ReadAsync(guide, access.CanEdit, cancellationToken) is not { } readable)
        {
            return Results.NotFound();
        }

        var print = await documents.LoadAsync(guide, readable, step => GuideImageEndpoints.StepImagePath(guide.Id, step.Id), time.GetUtcNow().UtcDateTime, cancellationToken);
        return Page(context, print, l);
    }

    private static async Task<IResult> SharedPrintAsync(
        string token,
        HttpContext context,
        SharingService sharing,
        Guides.ShareLinkUnlocks unlocks,
        CurrentWorkspace current,
        GuideReaders readers,
        GuidePrintDocuments documents,
        IStringLocalizer<SharedResource> l,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        // As the link's own page: a password asks there first, and a workspace link asks members to sign in there.
        var link = await sharing.ResolveAsync(token, context.User.FindUserId(), unlocks.For(context), cancellationToken);
        if (link.Status != ShareLinkStatus.Open || link.Guide is not { } guide)
        {
            return link.Status is ShareLinkStatus.SignInRequired or ShareLinkStatus.PasswordRequired
                ? Results.Redirect($"/s/{Uri.EscapeDataString(token)}")
                : Results.NotFound();
        }

        if (link.Access == LinkAccess.Workspace && await current.MustSetUpTwoFactorAsync(guide.WorkspaceId, cancellationToken))
        {
            return Results.Redirect(TwoFactorRequirement.SetUpUrl(context.Request));
        }

        // COL-04: a link is for readers.
        if (await readers.ReadAsync(guide, seesDraft: false, cancellationToken) is not { } readable)
        {
            return Results.NotFound();
        }

        var print = await documents.LoadAsync(guide, readable, step => SharedGuideEndpoints.StepImagePath(token, step.Id), time.GetUtcNow().UtcDateTime, cancellationToken);
        return Page(context, print, l);
    }

    /// <summary>
    /// The print view, under a policy of its own: nothing but its style (by nonce), its images and the print script
    /// from this server, framed by nothing else.
    /// </summary>
    private static IResult Page(HttpContext context, PrintDocument print, IStringLocalizer l)
    {
        var nonce = context.GetCspNonce();
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = $"default-src 'none'; img-src 'self'; style-src 'nonce-{nonce}'; script-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
        headers.CacheControl = "no-store";
        // L10N-06: its dates in the reader's culture (the request's) and time zone (UTC for visitors).
        var document = print.Document with { TimeZone = context.User.GetTimeZoneId() };
        return Results.Content(GuidePrintView.RenderForBrowser(document, l, print.UrlOf, nonce, Script), "text/html; charset=utf-8");
    }
}
