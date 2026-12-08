using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Security;
using Nabu.Web.Accounts;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// SEC-03 (ADR 0036): the second step with one of the account's recovery codes, for someone without their phone.
/// Each code works once; wrong codes count towards lockout (SEC-11).
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
[LocalAccountsOnly]
public sealed class LoginWithRecoveryCodeModel(SignInManager<NabuUser> signIn, IOptions<LocalAccountOptions> local, IOptions<IdentityOptions> identity, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    [Required]
    [Display(Name = "Recovery code")]
    public string RecoveryCode { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!local.Value.Enabled)
        {
            return NotFound();
        }

        return await signIn.GetTwoFactorAuthenticationUserAsync() is null ? RedirectToPage("/Account/Login", new { ReturnUrl }) : Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!local.Value.Enabled)
        {
            return NotFound();
        }

        if (await signIn.GetTwoFactorAuthenticationUserAsync() is null)
        {
            return RedirectToPage("/Account/Login", new { ReturnUrl });
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await signIn.TwoFactorRecoveryCodeSignInAsync(RecoveryCode.Replace(" ", string.Empty, StringComparison.Ordinal));
        if (result.Succeeded)
        {
            TempData["StatusMessage"] = l["You signed in with a recovery code, which now no longer works. Set up your authenticator app again, or make new recovery codes, under Two-factor sign-in on your profile."].Value;
            return Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl) : RedirectToPage("/Index");
        }

        var lockout = identity.Value.Lockout;
        ModelState.AddModelError(string.Empty, result.IsLockedOut
            ? l["Too many wrong codes: the account is locked for {0} minutes.", lockout.DefaultLockoutTimeSpan.TotalMinutes.ToString("0", CultureInfo.CurrentCulture)]
            : l["That recovery code is not right, or it was already used."]);
        RecoveryCode = string.Empty;
        return Page();
    }
}
