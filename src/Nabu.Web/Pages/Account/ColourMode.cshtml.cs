using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// BRD-06 (ADR 0030): saves the colour mode chosen in the user menu (light, dark or as the device is set) and goes back
/// to the page it was chosen on. The choice travels in the sign-in cookie, so every page applies it before painting.
/// </summary>
[Authorize]
public sealed class ColourModeModel(UserManager<NabuUser> users, SignInManager<NabuUser> signIn) : PageModel
{
    public IActionResult OnGet() => RedirectToPage("/Account/Profile");

    public async Task<IActionResult> OnPostAsync(ColourMode mode, string? returnUrl)
    {
        if (!ModelState.IsValid || !Enum.IsDefined(mode))
        {
            return BadRequest();
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (user.ColourMode != mode)
        {
            user.ColourMode = mode;
            var result = await users.UpdateAsync(user);
            if (!result.Succeeded)
            {
                return BadRequest();
            }

            await signIn.RefreshSignInAsync(user);
        }

        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/");
    }
}
