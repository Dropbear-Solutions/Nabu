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
/// SEC-03 (ADR 0036): the second step of a password sign-in when two-factor sign-in is on: a code from the
/// authenticator app, optionally remembering this browser for 30 days. Wrong codes count towards lockout (SEC-11).
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
[LocalAccountsOnly]
public sealed class LoginWith2faModel(SignInManager<NabuUser> signIn, IOptions<LocalAccountOptions> local, IOptions<IdentityOptions> identity, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    [Required]
    [Display(Name = "Code from your authenticator app")]
    public string Code { get; set; } = string.Empty;

    [BindProperty]
    [Display(Name = "Don't ask again on this browser for 30 days")]
    public bool RememberBrowser { get; set; }

    [BindProperty(SupportsGet = true)]
    public bool RememberMe { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!local.Value.Enabled)
        {
            return NotFound();
        }

        // Only after the right password: otherwise back to the start.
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

        var result = await signIn.TwoFactorAuthenticatorSignInAsync(Code, RememberMe, RememberBrowser);
        if (result.Succeeded)
        {
            return Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl) : RedirectToPage("/Index");
        }

        var lockout = identity.Value.Lockout;
        ModelState.AddModelError(string.Empty, result.IsLockedOut
            ? l["Too many wrong codes: the account is locked for {0} minutes.", lockout.DefaultLockoutTimeSpan.TotalMinutes.ToString("0", CultureInfo.CurrentCulture)]
            : l["That code is not right, or it was already used. Wait for the next code in your app and try again."]);
        Code = string.Empty;
        return Page();
    }
}
