using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.HoneyTraps;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// SEC-01, SEC-02: self-registration, only when <c>Authentication:LocalAccounts:AllowSelfRegistration</c> is true.
/// Otherwise accounts are created by accepting an invitation. A new account owns a new workspace.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
[HoneyField] // SEC-20
[LocalAccountsOnly]
public sealed class RegisterModel(AccountService accounts, PasswordRules passwordRules, IOptions<LocalAccountOptions> local) : PageModel
{
    [BindProperty]
    public RegisterInput Input { get; set; } = new();

    public PasswordRules PasswordRules => passwordRules;

    public bool RegistrationOpen => local.Value.Enabled && local.Value.AllowSelfRegistration;

    /// <summary>True after a successful post: "check your email".</summary>
    public bool Sent { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken) =>
        await accounts.AnyUsersAsync(cancellationToken) ? Page() : RedirectToPage("/Setup/Index");

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (!RegistrationOpen || !await accounts.AnyUsersAsync(cancellationToken))
        {
            return NotFound();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await accounts.RegisterAsync(Input.WorkspaceName, Input.DisplayName, Input.Email, Input.Password, cancellationToken);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error);
            }

            return Page();
        }

        Sent = true;
        return Page();
    }
}

public sealed class RegisterInput
{
    [Required]
    [StringLength(100)]
    [Display(Name = "Your name")]
    public string DisplayName { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [StringLength(256)]
    [Display(Name = "Email")]
    public string Email { get; set; } = string.Empty;

    [Required]
    [StringLength(100)]
    [Display(Name = "Workspace name")]
    public string WorkspaceName { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Compare(nameof(Password), ErrorMessage = "The passwords don't match.")]
    [Display(Name = "Confirm password")]
    public string ConfirmPassword { get; set; } = string.Empty;
}
