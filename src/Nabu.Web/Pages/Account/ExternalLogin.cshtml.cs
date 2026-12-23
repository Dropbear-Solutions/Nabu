using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>SEC-16 and SEC-04: starts "Sign in with Microsoft" or with another OpenID Connect provider, and handles the result.</summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
public sealed class ExternalLoginModel(
    SignInManager<NabuUser> signIn,
    MicrosoftAccountService microsoft,
    ExternalAccountService external,
    IOptions<IdentityOptions> identity,
    IStringLocalizer<SharedResource> l) : PageModel
{
    public string Message { get; private set; } = string.Empty;

    /// <summary>SEC-04: the provider the sign-in was with, when it was not Microsoft.</summary>
    public string? ProviderName { get; private set; }

    public IActionResult OnGet() => RedirectToPage("/Account/Login");

    public IActionResult OnPost(string? returnUrl, bool reauthenticate)
    {
        if (!microsoft.IsConfigured)
        {
            return NotFound();
        }

        var callback = Url.Page("/Account/ExternalLogin", pageHandler: "Callback", values: new { returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null });
        var properties = signIn.ConfigureExternalAuthenticationProperties(MicrosoftSignIn.Scheme, callback);
        AskToSignInAgain(properties, reauthenticate);
        return Challenge(properties, MicrosoftSignIn.Scheme);
    }

    /// <summary>
    /// NFR-09 (ADR 0073): signing in again before a sensitive change asks the provider to check who it is again
    /// (<c>prompt=login</c>), rather than reuse the provider's own session.
    /// </summary>
    private static void AskToSignInAgain(AuthenticationProperties properties, bool reauthenticate)
    {
        if (reauthenticate)
        {
            properties.SetParameter(OpenIdConnectParameterNames.Prompt, OpenIdConnectPrompt.Login);
        }
    }

    public async Task<IActionResult> OnGetCallbackAsync(string? returnUrl, CancellationToken cancellationToken)
    {
        if (!microsoft.IsConfigured)
        {
            return NotFound();
        }

        var result = await microsoft.SignInAsync(cancellationToken);
        if (result.Status == MicrosoftSignInStatus.NeedsSetup)
        {
            // Keep the external cookie: the setup page creates the first account from it.
            return RedirectToPage("/Setup/Index");
        }

        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        if (result.Status == MicrosoftSignInStatus.SignedIn)
        {
            return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/");
        }

        var lockout = identity.Value.Lockout;
        Message = result.Status switch
        {
            MicrosoftSignInStatus.TenantRefused => l["Your Microsoft organisation isn't allowed to sign in to this Nabu server. Ask your administrator."],
            MicrosoftSignInStatus.LockedOut => l["This account is locked for {0} minutes after too many failed sign-in attempts.", lockout.DefaultLockoutTimeSpan.TotalMinutes.ToString("0", CultureInfo.CurrentCulture)],
            MicrosoftSignInStatus.NotAllowed => l["This account can't sign in yet. Ask your administrator."],
            MicrosoftSignInStatus.Deactivated => l["Your account has been deactivated, so you can't sign in. Ask an admin of your workspace to reactivate you."],
            MicrosoftSignInStatus.Blocked => l["Your account is blocked, because something done with it looked like part of an attack. Contact the people who run this Nabu server; they can let you back in."],
            MicrosoftSignInStatus.InvalidResponse => l["Microsoft didn't return the details Nabu needs. Try again."],
            MicrosoftSignInStatus.Failed => result.Error ?? l["Something went wrong. Try again."],
            _ => l["Your Microsoft account isn't linked to a Nabu account. If you already have one, sign in with your email address and password, then link Microsoft from your profile. Otherwise, ask your administrator for an invitation."],
        };
        return Page();
    }

    /// <summary>SEC-04: starts the sign-in with another OpenID Connect provider.</summary>
    public IActionResult OnPostProvider(string? provider, string? returnUrl, bool reauthenticate)
    {
        if (external.Find(provider) is not { } chosen)
        {
            return NotFound();
        }

        var callback = Url.Page("/Account/ExternalLogin", pageHandler: "ProviderCallback", values: new { provider = chosen.Id, returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null });
        var properties = signIn.ConfigureExternalAuthenticationProperties(chosen.Scheme, callback);
        AskToSignInAgain(properties, reauthenticate);
        return Challenge(properties, chosen.Scheme);
    }

    public async Task<IActionResult> OnGetProviderCallbackAsync(string? provider, string? returnUrl, CancellationToken cancellationToken)
    {
        if (external.Find(provider) is not { } chosen)
        {
            return NotFound();
        }

        ProviderName = chosen.DisplayName;
        var result = await external.SignInAsync(chosen, cancellationToken);
        if (result.Status == ExternalSignInStatus.NeedsSetup)
        {
            // Keep the external cookie: the setup page creates the first account from it.
            return RedirectToPage("/Setup/Index");
        }

        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        if (result.Status == ExternalSignInStatus.SignedIn)
        {
            return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/");
        }

        var lockout = identity.Value.Lockout;
        Message = result.Status switch
        {
            ExternalSignInStatus.LockedOut => l["This account is locked for {0} minutes after too many failed sign-in attempts.", lockout.DefaultLockoutTimeSpan.TotalMinutes.ToString("0", CultureInfo.CurrentCulture)],
            ExternalSignInStatus.NotAllowed => l["This account can't sign in yet. Ask your administrator."],
            ExternalSignInStatus.Deactivated => l["Your account has been deactivated, so you can't sign in. Ask an admin of your workspace to reactivate you."],
            ExternalSignInStatus.Blocked => l["Your account is blocked, because something done with it looked like part of an attack. Contact the people who run this Nabu server; they can let you back in."],
            ExternalSignInStatus.InvalidResponse => l["{0} didn't return the details Nabu needs. Try again.", chosen.DisplayName],
            ExternalSignInStatus.DomainRefused => l["Your {0} account's email address isn't in a domain this server accepts. Ask your administrator.", chosen.DisplayName],
            ExternalSignInStatus.Failed => result.Error ?? l["Something went wrong. Try again."],
            _ => l["Your {0} account isn't linked to a Nabu account. If you already have one, sign in another way, then link {0} from your profile. Otherwise, ask your administrator for an invitation to the email address {0} has verified for you.", chosen.DisplayName],
        };
        return Page();
    }
}
