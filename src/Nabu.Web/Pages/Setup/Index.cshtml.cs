using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Setup;

/// <summary>ADR 0003: creates the first account and workspace, guarded by the setup code from the server log.</summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
public sealed class IndexModel(
    AccountService accounts,
    SetupCodeService setup,
    SignInManager<NabuUser> signIn,
    MicrosoftAccountService microsoft,
    ExternalAccountService external,
    PasswordRules passwordRules,
    IOptions<LocalAccountOptions> local,
    IStringLocalizer<SharedResource> l) : PageModel
{
    // Explicit names stop MVC binding the form that wasn't posted from unprefixed keys (and validating it there).
    [BindProperty(Name = nameof(Input))]
    public SetupInput Input { get; set; } = new();

    [BindProperty(Name = nameof(MicrosoftInput))]
    public MicrosoftSetupInput MicrosoftInput { get; set; } = new();

    /// <summary>SEC-16: the Microsoft account waiting to become the first account, if the person chose Microsoft.</summary>
    public MicrosoftIdentity? Microsoft { get; private set; }

    /// <summary>SEC-04: the account at another OpenID Connect provider waiting to become the first account.</summary>
    public ExternalIdentity? External { get; private set; }

    public PasswordRules PasswordRules => passwordRules;

    public bool LocalAccountsEnabled => local.Value.Enabled;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!setup.IsActive || await accounts.AnyUsersAsync(cancellationToken))
        {
            return RedirectToPage("/Account/Login");
        }

        await LoadMicrosoftAsync();
        External = Microsoft is null ? await external.GetPendingIdentityAsync() : null;
        return Page();
    }

    /// <summary>SEC-04: creates the first account from the sign-in with another provider in the external cookie.</summary>
    public async Task<IActionResult> OnPostProviderAsync(CancellationToken cancellationToken)
    {
        External = await external.GetPendingIdentityAsync();
        ModelState.RemoveInput(nameof(Input));
        if (External is not { } identity)
        {
            ModelState.AddModelError(string.Empty, l["Your sign-in has expired. Sign in again."]);
            return Page();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await setup.RunExclusiveAsync(
            async () =>
            {
                if (!setup.IsActive || await accounts.AnyUsersAsync(cancellationToken))
                {
                    return AccountResult.Fail(AlreadySetUp);
                }

                if (!setup.Matches(MicrosoftInput.SetupCode))
                {
                    return AccountResult.Fail(WrongCode);
                }

                var created = await accounts.CreateExternalAccountAsync(identity, MicrosoftInput.WorkspaceName, cancellationToken);
                if (created.Succeeded)
                {
                    setup.Retire();
                }

                return created;
            },
            cancellationToken);

        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error);
            }

            return Page();
        }

        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        await signIn.SignInAsync(result.User!, isPersistent: false, identity.Scheme);
        TempData["StatusMessage"] = l["Welcome to Nabu. Your workspace is ready."].Value;
        return RedirectToPage("/Index");
    }

    /// <summary>SEC-16: creates the first account from the Microsoft sign-in in the external cookie.</summary>
    public async Task<IActionResult> OnPostMicrosoftAsync(CancellationToken cancellationToken)
    {
        await LoadMicrosoftAsync();
        ModelState.RemoveInput(nameof(Input));

        if (Microsoft is null)
        {
            ModelState.AddModelError(string.Empty, l["Your Microsoft sign-in has expired. Sign in with Microsoft again."]);
            return Page();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var identity = Microsoft;
        var result = await setup.RunExclusiveAsync(
            async () =>
            {
                if (!setup.IsActive || await accounts.AnyUsersAsync(cancellationToken))
                {
                    return AccountResult.Fail(AlreadySetUp);
                }

                if (!setup.Matches(MicrosoftInput.SetupCode))
                {
                    return AccountResult.Fail(WrongCode);
                }

                // ADR 0010: the first workspace is bound to the owner's work or school tenant (never to personal accounts).
                var created = await accounts.CreateMicrosoftAccountAsync(identity, MicrosoftInput.WorkspaceName, identity.TenantId, cancellationToken);
                if (created.Succeeded)
                {
                    setup.Retire();
                }

                return created;
            },
            cancellationToken);

        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error);
            }

            return Page();
        }

        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        await signIn.SignInAsync(result.User!, isPersistent: false, MicrosoftSignIn.Scheme);
        TempData["StatusMessage"] = l["Welcome to Nabu. Your workspace is ready."].Value;
        return RedirectToPage("/Index");
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (!LocalAccountsEnabled)
        {
            return NotFound();
        }

        ModelState.RemoveInput(nameof(MicrosoftInput));
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await setup.RunExclusiveAsync(
            async () =>
            {
                if (!setup.IsActive || await accounts.AnyUsersAsync(cancellationToken))
                {
                    return AccountResult.Fail(AlreadySetUp);
                }

                if (!setup.Matches(Input.SetupCode))
                {
                    return AccountResult.Fail(WrongCode);
                }

                var created = await accounts.CreateFirstAccountAsync(Input.WorkspaceName, Input.DisplayName, Input.Email, Input.Password, cancellationToken);
                if (created.Succeeded)
                {
                    setup.Retire();
                }

                return created;
            },
            cancellationToken);

        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error);
            }

            return Page();
        }

        await signIn.SignInAsync(result.User!, isPersistent: false);
        TempData["StatusMessage"] = l["Welcome to Nabu. Your workspace is ready."].Value;
        return RedirectToPage("/Index");
    }

    private string AlreadySetUp => l["Nabu is already set up. Sign in instead."];

    private string WrongCode => l["The setup code is not correct. Copy it from the server log (docker compose logs web)."];

    private async Task LoadMicrosoftAsync()
    {
        var identity = microsoft.IsConfigured ? await microsoft.GetPendingIdentityAsync() : null;
        if (identity is not null && !microsoft.IsTenantAllowed(identity))
        {
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
            ModelState.AddModelError(string.Empty, l["Your Microsoft organisation isn't allowed to sign in to this Nabu server."]);
            identity = null;
        }

        Microsoft = identity;
    }
}

public sealed class MicrosoftSetupInput
{
    [Required]
    [Display(Name = "Setup code")]
    public string SetupCode { get; set; } = string.Empty;

    [Required]
    [StringLength(100)]
    [Display(Name = "Workspace name")]
    public string WorkspaceName { get; set; } = string.Empty;
}

public sealed class SetupInput
{
    [Required]
    [Display(Name = "Setup code")]
    public string SetupCode { get; set; } = string.Empty;

    [Required]
    [StringLength(100)]
    [Display(Name = "Workspace name")]
    public string WorkspaceName { get; set; } = string.Empty;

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
    [DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    [Required]
    [DataType(DataType.Password)]
    [Compare(nameof(Password), ErrorMessage = "The passwords don't match.")]
    [Display(Name = "Confirm password")]
    public string ConfirmPassword { get; set; } = string.Empty;
}
