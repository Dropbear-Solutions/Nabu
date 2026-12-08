using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Nabu.Core.Accounts;
using Nabu.Core.Events;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// SEC-02, SEC-17: chooses a new password from an emailed link; the policy is shown and checked in the browser and on
/// the server. SEC-12 (ADR 0038): every browser signed in to the account is signed out at once.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
[LocalAccountsOnly]
public sealed class ResetPasswordModel(
    UserManager<NabuUser> users,
    UserSessionService sessions,
    PasswordRules passwordRules,
    IDomainEvents events,
    IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid UserId { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    [BindProperty]
    public ResetPasswordInput Input { get; set; } = new();

    public PasswordRules PasswordRules => passwordRules;

    public bool Done { get; private set; }

    public IActionResult OnGet() => Page();

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var token = AccountService.Decode(Code);
        var user = token is null ? null : await users.FindByIdAsync(UserId.ToString());
        if (user is null || token is null)
        {
            ModelState.AddModelError(string.Empty, l["This link has expired or is not valid. Ask for a new one."]);
            return Page();
        }

        var result = await users.ResetPasswordAsync(user, token, Input.Password);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(
                    string.Empty,
                    error.Code == nameof(IdentityErrorDescriber.InvalidToken) ? l["This link has expired or is not valid. Ask for a new one."] : error.Description);
            }

            return Page();
        }

        // A successful reset proves control of the mailbox: lift any lockout.
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        await sessions.EndOthersAsync(user.Id, keep: null, HttpContext.RequestAborted);
        await events.PublishAsync(new PasswordReset(user.Id) { ActorUserId = user.Id }, HttpContext.RequestAborted);
        Done = true;
        return Page();
    }
}

public sealed class ResetPasswordInput
{
    [Required]
    [DataType(DataType.Password)]
    [Display(Name = "New password")]
    public string Password { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Compare(nameof(Password), ErrorMessage = "The passwords don't match.")]
    [Display(Name = "Confirm new password")]
    public string ConfirmPassword { get; set; } = string.Empty;
}
