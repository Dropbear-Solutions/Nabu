using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.HoneyTraps;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>SEC-02: emails a reset link. The response is the same whether or not the address has an account.</summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
[HoneyField] // SEC-20
[LocalAccountsOnly]
public sealed class ForgotPasswordModel(AccountService accounts, DecoyAccounts decoys, IOptions<LocalAccountOptions> local) : PageModel
{
    [BindProperty]
    [Required]
    [EmailAddress]
    [Display(Name = "Email")]
    public string Email { get; set; } = string.Empty;

    public bool Sent { get; private set; }

    public IActionResult OnGet() => local.Value.Enabled ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (!local.Value.Enabled)
        {
            return NotFound();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        await accounts.RequestPasswordResetAsync(Email, cancellationToken);
        await decoys.CheckAsync(HttpContext, Email); // SEC-20
        Sent = true;
        return Page();
    }
}
