using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.HoneyTraps;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>SEC-01, SEC-11: email + password sign-in with lockout. Messages never reveal whether an address has an account.</summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
[HoneyField] // SEC-20
public sealed partial class LoginModel(
    SignInManager<NabuUser> signIn,
    UserManager<NabuUser> users,
    AccountService accounts,
    IOptions<LocalAccountOptions> local,
    IOptions<IdentityOptions> identity,
    ExternalAccountService external,
    AccessBlockService blocks,
    DecoyAccounts decoys,
    IDomainEvents events,
    IStringLocalizer<SharedResource> l,
    ILogger<LoginModel> logger) : PageModel
{
    [BindProperty]
    public LoginInput Input { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    /// <summary>
    /// NFR-09 (ADR 0073): set when a sensitive change needs a recent sign-in. The person, already signed in, signs in
    /// again (any way they can) and goes back to <see cref="ReturnUrl"/>.
    /// </summary>
    [BindProperty(SupportsGet = true)]
    public bool Reauthenticate { get; set; }

    /// <summary>Set to "microsoft" when Microsoft sign-in did not complete (cancelled or failed at Microsoft).</summary>
    [FromQuery(Name = "error")]
    public string? Error { get; set; }

    public bool LocalAccountsEnabled => local.Value.Enabled;

    /// <summary>SEC-04: the provider whose sign-in did not complete (<c>?error={id}</c>), by name.</summary>
    public string? FailedProvider => external.Find(Error)?.DisplayName;

    public bool AllowSelfRegistration => local.Value.Enabled && local.Value.AllowSelfRegistration;

    /// <summary>Shown when the password was right but the email address is not confirmed yet.</summary>
    public bool NeedsConfirmation { get; private set; }

    /// <summary>USR-08: shown when the password was right but the account is deactivated.</summary>
    public bool IsDeactivated { get; private set; }

    /// <summary>SEC-20: shown when the password was right but a honey trap blocked the account.</summary>
    public bool IsBlocked { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!await accounts.AnyUsersAsync(cancellationToken))
        {
            return RedirectToPage("/Setup/Index");
        }

        if (User.Identity?.IsAuthenticated != true)
        {
            Reauthenticate = false;
            return Page();
        }

        if (!Reauthenticate)
        {
            return RedirectToReturnUrl();
        }

        // Signing in again: the address is filled in, and "keep me signed in" stays as it was.
        Input.Email = (await users.GetUserAsync(User))?.Email ?? string.Empty;
        Input.RememberMe = (await HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Properties?.IsPersistent == true;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!LocalAccountsEnabled)
        {
            return NotFound();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var user = await users.FindByEmailAsync(Input.Email.Trim());
        if (user is null)
        {
            accounts.SimulatePasswordCheck(Input.Password);

            // ADM-04: recorded without the address typed, which may be anyone's. It matches no account, so the Owners of
            // the server's workspace read it, with the client address and browser (ADR 0084).
            await events.PublishAsync(new UserSignInFailed(null, SignInMethods.Password, UserSignInFailed.InvalidCredentials), HttpContext.RequestAborted);
            await decoys.CheckAsync(HttpContext, Input.Email); // SEC-20
            return Failed();
        }

        var blocked = await blocks.IsUserBlockedAsync(user.Id, HttpContext.RequestAborted);
        if (user.DeactivatedUtc is not null || blocked)
        {
            // USR-08 (ADR 0035), SEC-20 (ADR 0091): no sign-in at all; as for an unconfirmed address, only someone who
            // knows the password learns why. Wrong passwords still count towards the lockout (SEC-11), so the password
            // cannot be guessed at leisure for when the account comes back.
            var known = !await users.IsLockedOutAsync(user) && await users.CheckPasswordAsync(user, Input.Password);
            if (!known)
            {
                await users.AccessFailedAsync(user);
            }

            IsDeactivated = known && user.DeactivatedUtc is not null;
            IsBlocked = known && !IsDeactivated;
            var refused = !known ? UserSignInFailed.InvalidCredentials : IsDeactivated ? UserSignInFailed.Deactivated : UserSignInFailed.Blocked;
            await events.PublishAsync(new UserSignInFailed(user.Id, SignInMethods.Password, refused) { ActorUserId = user.Id }, HttpContext.RequestAborted);
            return known ? Page() : Failed();
        }

        if (!user.EmailConfirmed)
        {
            // Only say "confirm your email" to someone who knows the password.
            NeedsConfirmation = await users.CheckPasswordAsync(user, Input.Password);
            var reason = NeedsConfirmation ? UserSignInFailed.NotAllowed : UserSignInFailed.InvalidCredentials;
            await events.PublishAsync(new UserSignInFailed(user.Id, SignInMethods.Password, reason) { ActorUserId = user.Id }, HttpContext.RequestAborted);
            return NeedsConfirmation ? Page() : Failed();
        }

        var result = await signIn.PasswordSignInAsync(user, Input.Password, Input.RememberMe, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            LogSignedIn(user.Id);
            return RedirectToReturnUrl();
        }

        if (result.RequiresTwoFactor)
        {
            // SEC-03: the right password; the second step finishes the sign-in.
            return RedirectToPage("/Account/LoginWith2fa", new { ReturnUrl = Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : null, Input.RememberMe });
        }

        LogFailed(user.Id, result.IsLockedOut);
        return Failed();
    }

    private PageResult Failed()
    {
        var lockout = identity.Value.Lockout;
        ModelState.AddModelError(string.Empty, l[
            "The email address or password is incorrect. After {0} failed attempts an account is locked for {1} minutes.",
            lockout.MaxFailedAccessAttempts,
            lockout.DefaultLockoutTimeSpan.TotalMinutes.ToString("0", CultureInfo.CurrentCulture)]);
        return Page();
    }

    private IActionResult RedirectToReturnUrl() => Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl) : RedirectToPage("/Index");

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} signed in with a password")]
    private partial void LogSignedIn(Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed password sign-in for user {UserId} (locked out: {LockedOut})")]
    private partial void LogFailed(Guid userId, bool lockedOut);
}

public sealed class LoginInput
{
    [Required]
    [EmailAddress]
    [Display(Name = "Email")]
    public string Email { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    [Display(Name = "Keep me signed in")]
    public bool RememberMe { get; set; }
}
