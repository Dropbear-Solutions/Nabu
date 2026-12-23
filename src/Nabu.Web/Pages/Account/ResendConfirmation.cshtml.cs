using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.HoneyTraps;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>SEC-02: sends the confirmation link again. The response is the same whether or not the address has an account.</summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
[HoneyField] // SEC-20
[LocalAccountsOnly]
public sealed class ResendConfirmationModel(UserManager<NabuUser> users, AccountService accounts) : PageModel
{
    [BindProperty]
    [Required]
    [EmailAddress]
    [Display(Name = "Email")]
    public string Email { get; set; } = string.Empty;

    public bool Sent { get; private set; }

    public void OnGet(string? email) => Email = email ?? string.Empty;

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var user = await users.FindByEmailAsync(Email.Trim());
        if (user is { EmailConfirmed: false })
        {
            await accounts.SendConfirmationEmailAsync(user, cancellationToken);
        }

        Sent = true;
        return Page();
    }
}
