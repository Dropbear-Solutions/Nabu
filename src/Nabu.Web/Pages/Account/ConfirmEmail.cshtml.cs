using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;

namespace Nabu.Web.Pages.Account;

/// <summary>SEC-02: confirms an email address from the emailed link.</summary>
[AllowAnonymous]
[LocalAccountsOnly]
public sealed class ConfirmEmailModel(UserManager<NabuUser> users) : PageModel
{
    public bool Confirmed { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid userId, string? code)
    {
        var token = AccountService.Decode(code);
        var user = token is null ? null : await users.FindByIdAsync(userId.ToString());
        if (user is not null && token is not null)
        {
            Confirmed = user.EmailConfirmed || (await users.ConfirmEmailAsync(user, token)).Succeeded;
        }

        return Page();
    }
}
