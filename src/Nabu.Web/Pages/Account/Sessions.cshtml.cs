using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// SEC-12 (ADR 0038): the browsers signed in to the person's account (server-side sessions) and their signed-in browser
/// extensions (SEC-09), each with "Sign out", and "Sign out of every other browser". Only the person's own sessions and
/// extension sign-ins can be ended: any other ID answers 404.
/// </summary>
public sealed class SessionsModel(
    UserSessionService sessions,
    ExtensionSignIns extensions,
    SignInManager<NabuUser> signIn,
    RecentSignIn recent,
    IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<UserSessionView> Browsers { get; private set; } = [];

    public IReadOnlyList<ExtensionSignIn> Extensions { get; private set; } = [];

    /// <summary>The session of the browser showing the page.</summary>
    public Guid? CurrentSessionId => HttpContext.CurrentSessionId();

    public int Others => Browsers.Count(b => b.Id != CurrentSessionId);

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        Browsers = await sessions.ListAsync(userId, cancellationToken);
        Extensions = await extensions.ListAsync(userId, cancellationToken);
    }

    /// <summary>Signs one browser out; this browser's own entry signs out here.</summary>
    public async Task<IActionResult> OnPostEndAsync(Guid id, CancellationToken cancellationToken)
    {
        if (id == CurrentSessionId)
        {
            await signIn.SignOutAsync();
            ClearSiteData.Add(Response);
            TempData["StatusMessage"] = l["You have signed out."].Value;
            return RedirectToPage("/Account/Login");
        }

        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Sessions"));
        }

        if (!await sessions.EndAsync(User.GetUserId(), id, cancellationToken))
        {
            return NotFound();
        }

        TempData["StatusMessage"] = l["That browser is signed out. It has to sign in again."].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostEndOthersAsync(CancellationToken cancellationToken)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Sessions"));
        }

        var ended = await sessions.EndOthersAsync(User.GetUserId(), CurrentSessionId, cancellationToken);
        TempData["StatusMessage"] = (ended switch
        {
            0 => l["No other browser was signed in."],
            1 => l["Signed out of 1 other browser."],
            _ => l["Signed out of {0} other browsers.", ended],
        }).Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSignOutExtensionAsync(Guid id, CancellationToken cancellationToken)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Sessions"));
        }

        var desktop = (await extensions.ListAsync(User.GetUserId(), cancellationToken)).Any(e => e.Id == id && e.Desktop);
        if (!await extensions.SignOutAsync(User.GetUserId(), id, cancellationToken))
        {
            return NotFound();
        }

        TempData["StatusMessage"] = desktop
            ? l["The desktop recorder is signed out. It has to sign in again before it can record."].Value
            : l["The browser extension is signed out. It has to sign in again before it can record."].Value;
        return RedirectToPage();
    }
}
