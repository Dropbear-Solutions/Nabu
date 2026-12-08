using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;
using Nabu.Core.Events;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// SEC-01, SEC-17: changes the password. SEC-12 (ADR 0038): every other browser signed in to the account is signed out
/// at once; this one stays signed in.
/// </summary>
[EnableRateLimiting(RateLimits.SignIn)]
[LocalAccountsOnly]
public sealed class ChangePasswordModel(
    UserManager<NabuUser> users,
    SignInManager<NabuUser> signIn,
    UserSessionService sessions,
    PasswordRules passwordRules,
    IOptions<LocalAccountOptions> local,
    IDomainEvents events,
    RecentSignIn recent,
    IStringLocalizer<SharedResource> l) : PageModel
{
    // Explicit names stop MVC binding the form that wasn't posted from unprefixed keys (and validating it there).
    [BindProperty(Name = nameof(Input))]
    public ChangePasswordInput Input { get; set; } = new();

    /// <summary>SEC-16: accounts created with Microsoft have no password until they set one here.</summary>
    [BindProperty(Name = nameof(SetInput))]
    public SetPasswordInput SetInput { get; set; } = new();

    public bool LocalAccountsEnabled => local.Value.Enabled;

    public PasswordRules PasswordRules => passwordRules;

    public bool HasPassword { get; private set; } = true;

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        HasPassword = await users.HasPasswordAsync(user);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        ModelState.RemoveInput(nameof(SetInput));
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await users.ChangePasswordAsync(user, Input.CurrentPassword, Input.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(
                    string.Empty,
                    error.Code == nameof(IdentityErrorDescriber.PasswordMismatch) ? l["Your current password is incorrect."] : error.Description);
            }

            return Page();
        }

        await sessions.EndOthersAsync(user.Id, HttpContext.CurrentSessionId(), HttpContext.RequestAborted);
        await signIn.RefreshSignInAsync(user);
        await events.PublishAsync(new PasswordChanged(user.Id) { ActorUserId = user.Id }, HttpContext.RequestAborted);
        TempData["StatusMessage"] = l["Your password has been changed."].Value;
        return RedirectToPage("/Account/Profile");
    }

    /// <summary>Adds a password to an account that has none (for example one created with Microsoft).</summary>
    public async Task<IActionResult> OnPostSetAsync()
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/ChangePassword"));
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!LocalAccountsEnabled || await users.HasPasswordAsync(user))
        {
            return RedirectToPage();
        }

        HasPassword = false;
        ModelState.RemoveInput(nameof(Input));
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await users.AddPasswordAsync(user, SetInput.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error.Description);
            }

            return Page();
        }

        await sessions.EndOthersAsync(user.Id, HttpContext.CurrentSessionId(), HttpContext.RequestAborted);
        await signIn.RefreshSignInAsync(user);
        await events.PublishAsync(new PasswordChanged(user.Id) { ActorUserId = user.Id }, HttpContext.RequestAborted);
        TempData["StatusMessage"] = l["Your password has been set. You can now also sign in with your email address and password."].Value;
        return RedirectToPage("/Account/Profile");
    }
}

public sealed class SetPasswordInput
{
    [Required]
    [DataType(DataType.Password)]
    [Display(Name = "New password")]
    public string NewPassword { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Compare(nameof(NewPassword), ErrorMessage = "The passwords don't match.")]
    [Display(Name = "Confirm new password")]
    public string ConfirmPassword { get; set; } = string.Empty;
}

public sealed class ChangePasswordInput
{
    [Required]
    [DataType(DataType.Password)]
    [Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Display(Name = "New password")]
    public string NewPassword { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Compare(nameof(NewPassword), ErrorMessage = "The passwords don't match.")]
    [Display(Name = "Confirm new password")]
    public string ConfirmPassword { get; set; } = string.Empty;
}
