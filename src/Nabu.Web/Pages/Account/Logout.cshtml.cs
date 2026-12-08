using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;

namespace Nabu.Web.Pages.Account;

/// <summary>Sign-out is a POST (with antiforgery) so a link or image cannot sign people out.</summary>
[AllowAnonymous]
public sealed class LogoutModel(SignInManager<NabuUser> signIn, IStringLocalizer<SharedResource> l) : PageModel
{
    public IActionResult OnGet() => User.Identity?.IsAuthenticated == true ? Page() : RedirectToPage("/Account/Login");

    public async Task<IActionResult> OnPostAsync()
    {
        await signIn.SignOutAsync();
        ClearSiteData.Add(Response);
        TempData["StatusMessage"] = l["You have signed out."].Value;
        return RedirectToPage("/Account/Login");
    }
}
