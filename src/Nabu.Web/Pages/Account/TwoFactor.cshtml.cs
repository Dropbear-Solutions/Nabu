using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// SEC-03 (ADR 0036): two-factor sign-in for the signed-in person: set up an authenticator app (a QR code and the key),
/// replace the recovery codes, turn it off, forget this browser. Every change asks for the password; wrong passwords
/// count towards lockout. Accounts without a password sign in through their identity provider, which brings its own
/// second factor, so there is nothing to set up for them here. When a workspace or the server requires two-factor
/// sign-in, the page says so, comes back to the page that sent the person here once it is set up, and does not offer
/// to turn it off.
/// </summary>
[EnableRateLimiting(RateLimits.SignIn)]
[LocalAccountsOnly]
public sealed class TwoFactorModel(
    UserManager<NabuUser> users,
    SignInManager<NabuUser> signIn,
    TwoFactorService twoFactor,
    IOptions<LocalAccountOptions> local,
    IOptions<IdentityOptions> identity,
    Workspaces.CurrentWorkspace current,
    IStringLocalizer<SharedResource> l) : PageModel
{
    public TwoFactorStatus Status { get; private set; } = new(false, 0, false);

    /// <summary>SEC-03: the page that asked for two-factor sign-in, to go back to once it is set up.</summary>
    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string? SafeReturnUrl => Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : null;

    /// <summary>SEC-03: the server requires two-factor sign-in of everyone who signs in with a password.</summary>
    public bool RequiredByServer => local.Value.Require2fa;

    /// <summary>SEC-03: the person's workspaces that require two-factor sign-in, by name.</summary>
    public IReadOnlyList<string> RequiredBy { get; private set; } = [];

    /// <summary>SEC-03: two-factor sign-in is required of this person, so it cannot be turned off.</summary>
    public bool Required => Status.HasPassword && (RequiredByServer || RequiredBy.Count > 0);

    /// <summary>An app being set up: the QR code and the key are shown.</summary>
    public AuthenticatorSetup? Setup { get; private set; }

    /// <summary>Recovery codes just made, shown once.</summary>
    public IReadOnlyList<string>? RecoveryCodes { get; private set; }

    [BindProperty]
    public string? Password { get; set; }

    [BindProperty]
    public string? Code { get; set; }

    public async Task<IActionResult> OnGetAsync() => await LoadAsync() is null ? NotFound() : Page();

    /// <summary>Starts setting up an app (a new one, or another one when two-factor is on).</summary>
    public async Task<IActionResult> OnPostBeginAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return NotFound();
        }

        if (!Status.HasPassword)
        {
            return Page();
        }

        Setup = await twoFactor.BeginAsync(user);
        return Page();
    }

    public async Task<IActionResult> OnPostConfirmAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return NotFound();
        }

        var (outcome, codes) = await twoFactor.ConfirmAsync(user, Password, Code);
        if (outcome != TwoFactorOutcome.Done)
        {
            AddError(outcome);
            Setup = await twoFactor.PendingAsync(user);
            return Page();
        }

        RecoveryCodes = codes;
        Status = await twoFactor.StatusAsync(user);
        TempData.Remove("StatusMessage");
        ViewData["Done"] = l["Two-factor sign-in is on. Other browsers signed in to your account must sign in again."].Value;
        return Page();
    }

    public async Task<IActionResult> OnPostRecoveryCodesAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return NotFound();
        }

        var (outcome, codes) = await twoFactor.ReplaceRecoveryCodesAsync(user, Password);
        if (outcome != TwoFactorOutcome.Done)
        {
            AddError(outcome);
            return Page();
        }

        RecoveryCodes = codes;
        Status = await twoFactor.StatusAsync(user);
        ViewData["Done"] = l["New recovery codes are ready. The old ones no longer work."].Value;
        return Page();
    }

    public async Task<IActionResult> OnPostDisableAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return NotFound();
        }

        if (Required)
        {
            ModelState.AddModelError(string.Empty, l["Two-factor sign-in is required, so it can't be turned off. You can move it to another app or phone."]);
            return Page();
        }

        var outcome = await twoFactor.DisableAsync(user, Password);
        if (outcome != TwoFactorOutcome.Done)
        {
            AddError(outcome);
            return Page();
        }

        TempData["StatusMessage"] = l["Two-factor sign-in is off. Your password alone signs you in again."].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostForgetBrowserAsync()
    {
        if (await LoadAsync() is null)
        {
            return NotFound();
        }

        await signIn.ForgetTwoFactorClientAsync();
        TempData["StatusMessage"] = l["This browser will ask for a code again the next time you sign in."].Value;
        return RedirectToPage();
    }

    /// <summary>The person, or null when password sign-in is turned off on this server (SEC-18: the page does not exist).</summary>
    private async Task<NabuUser?> LoadAsync()
    {
        if (!local.Value.Enabled || await users.GetUserAsync(User) is not { } user)
        {
            return null;
        }

        Status = await twoFactor.StatusAsync(user);
        RequiredBy = (await current.GetAsync(HttpContext.RequestAborted))?.RequiringTwoFactor ?? [];
        return user;
    }

    private void AddError(TwoFactorOutcome outcome) => ModelState.AddModelError(string.Empty, outcome switch
    {
        TwoFactorOutcome.WrongPassword => l["Your password is not right."],
        TwoFactorOutcome.WrongCode => l["That code is not right. Check that the app shows Nabu, wait for the next code and try again."],
        TwoFactorOutcome.LockedOut => l["Too many wrong attempts: the account is locked for {0} minutes.", identity.Value.Lockout.DefaultLockoutTimeSpan.TotalMinutes.ToString("0", CultureInfo.CurrentCulture)],
        _ => l["Start again: choose Set up an authenticator app."],
    });
}
