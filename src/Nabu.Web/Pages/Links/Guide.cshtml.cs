using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Accounts;
using Nabu.Web.Endpoints;
using Nabu.Web.Guides;
using Nabu.Web.Pages.Guides;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Links;

/// <summary>
/// SHR-02: a guide opened through its share link. An "anyone" link needs no account; a workspace link sends a
/// visitor who is not signed in to sign in, and answers 404 to anyone who is not a member of the guide's workspace.
/// A revoked link, a deleted guide or a malformed token all answer 404, the same as a link that never existed.
/// Readers get flattened, blur-safe images only (PRV-02), through addresses tied to the link. A workspace link is a
/// way into the workspace, so a member who must first set up two-factor sign-in (SEC-03) is sent to do so.
/// SHR-04 (ADR 0060): a link with a password asks for it (after sign-in, for a workspace link); the browser then keeps
/// a cookie for that link until the password changes. An expired link (SHR-05) answers 404 like a revoked one.
/// ADR 0074: a page's link opens the page here, by the same rules, with its files from the link's addresses.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.ShareLink)]
public sealed class GuideModel(
    SharingService sharing,
    ShareLinkUnlocks unlocks,
    IPermissionService permissions,
    NabuDbContext db,
    GuideReaders readers,
    Pages.PageContentBuilder pageBuilder,
    Workspaces.CurrentWorkspace current,
    Nabu.Infrastructure.Analytics.ViewRecorder views,
    Workspaces.PageBrand brand,
    Microsoft.Extensions.Localization.IStringLocalizer<SharedResource> l) : PageModel
{
    public GuideContent? Guide { get; private set; }

    /// <summary>ADR 0074: the page a page's link opens.</summary>
    public Pages.PageContent? Document { get; private set; }

    /// <summary>What the link opens, so a password prompt can say so.</summary>
    public ItemType Type { get; private set; } = ItemType.Guide;

    /// <summary>SHR-04: the link asks for its password before it shows the guide.</summary>
    public bool AsksForPassword { get; private set; }

    /// <summary>SHR-04: why the password given was refused.</summary>
    public string? PasswordError { get; private set; }

    [BindProperty]
    public string? Password { get; set; }

    /// <summary>SHR-07 (ADR 0060): how the guide is shown, from the address's <c>mode</c>.</summary>
    [BindProperty(SupportsGet = true, Name = GuideModes.QueryName)]
    public string? ModeValue { get; set; }

    public GuideMode Mode => GuideModes.Parse(ModeValue);

    /// <summary>The signed-in viewer's address, for a visitor who can also open the guide in Nabu.</summary>
    public string? OpenInNabuUrl { get; private set; }

    public async Task<IActionResult> OnGetAsync(string token, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        var userId = User.FindUserId();
        var link = await sharing.ResolveAsync(token, userId, unlocks.For(HttpContext), cancellationToken);
        switch (link.Status)
        {
            case ShareLinkStatus.SignInRequired:
                return Challenge();
            case ShareLinkStatus.NotFound:
                return NotFound();
        }

        // BRD-01 and BRD-04 (ADR 0066): the page wears the guide's workspace colours, and its choice of credit.
        brand.UseShared(link.WorkspaceId);
        Type = link.Type;
        if (link.Status == ShareLinkStatus.PasswordRequired)
        {
            AsksForPassword = true;
            return Page();
        }

        if (link.Page is { } page)
        {
            if (link.Access == LinkAccess.Workspace && await current.MustSetUpTwoFactorAsync(page.WorkspaceId, cancellationToken))
            {
                return Redirect(TwoFactorRequirement.SetUpUrl(Request));
            }

            // COL-04 (ADR 0074): a link is for readers: the published version, and nothing before the first.
            Document = await pageBuilder.BuildForLinkAsync(page, token, userId, cancellationToken);
            if (Document.NotPublished)
            {
                return NotFound();
            }

            if (Document.Blocks.OfType<Pages.PageVideo>().Any(v => v.PlayerUrl is not null))
            {
                SecurityHeaders.AllowVideoPlayers(HttpContext);
            }

            if (userId is { } reader && await permissions.GetLevelAsync(reader, ItemRef.Page(page.Id), cancellationToken) >= AccessLevel.View)
            {
                OpenInNabuUrl = Url.Page("/Pages/Viewer", new { pageId = page.Id });
            }

            // ANL-01 (ADR 0074): a page read through its link counts as a guide does.
            await views.RecordAsync(Analytics.ViewRequests.From(HttpContext, page, userId, Core.Analytics.ViewSource.ShareLink), cancellationToken);
            return Page();
        }

        var guide = link.Guide!;
        if (link.Access == LinkAccess.Workspace && await current.MustSetUpTwoFactorAsync(guide.WorkspaceId, cancellationToken))
        {
            return Redirect(TwoFactorRequirement.SetUpUrl(Request));
        }

        // COL-04: a link is for readers: in a folder that requires approvals it shows the published version, and the
        // guide does not exist for it while none has been approved.
        if (await readers.ReadAsync(guide, seesDraft: false, cancellationToken) is not { } readable)
        {
            return NotFound();
        }

        Guide = await GuideContent.LoadAsync(db, guide, readable, (step, size) => SharedGuideEndpoints.StepImagePath(token, step.Id, size), cancellationToken) with
        {
            PrintUrl = GuidePrintEndpoints.SharedPrintPath(token),
        };
        if (userId is { } id && await permissions.GetLevelAsync(id, ItemRef.Guide(guide.Id), cancellationToken) >= AccessLevel.View)
        {
            OpenInNabuUrl = Url.Page("/Guides/Viewer", new { guideId = guide.Id });
        }

        // ANL-01 (ADR 0063): read through its link.
        await views.RecordAsync(Analytics.ViewRequests.From(HttpContext, guide, userId, Core.Analytics.ViewSource.ShareLink, Mode), cancellationToken);
        return Page();
    }

    /// <summary>SHR-04: checks the password; right, the browser remembers it for this link and the guide opens.</summary>
    public async Task<IActionResult> OnPostAsync(string token, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        var (outcome, key) = await sharing.UnlockAsync(token, User.FindUserId(), Password, Nabu.Web.Security.RateLimits.ClientKey(HttpContext), cancellationToken);
        switch (outcome)
        {
            case UnlockOutcome.NotFound:
                return NotFound();
            case UnlockOutcome.NotNeeded:
                return RedirectToPage(new { token });
            case UnlockOutcome.Unlocked:
                unlocks.Remember(HttpContext, key!.Value);
                return RedirectToPage(new { token });
            case UnlockOutcome.TooManyAttempts:
                PasswordError = l["Too many wrong passwords were given for this link. Try again in a quarter of an hour."];
                break;
            default:
                PasswordError = l["That password is not right."];
                break;
        }

        if ((await sharing.ResolveAsync(token, User.FindUserId(), unlocks.For(HttpContext), cancellationToken)) is { Status: not ShareLinkStatus.NotFound } resolved)
        {
            brand.UseShared(resolved.WorkspaceId);
            Type = resolved.Type;
        }

        AsksForPassword = true;
        return Page();
    }
}
