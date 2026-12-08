using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Accounts;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Invitations;

/// <summary>
/// USR-04: accepting an invitation. A signed-in user accepts if the invitation was sent to their address; someone
/// without an account creates one (the link proves the address); someone with an account signs in first.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.SignIn)]
public sealed class AcceptModel(
    WorkspaceService workspaces,
    AccountService accounts,
    UserManager<NabuUser> users,
    SignInManager<NabuUser> signIn,
    CurrentWorkspace current,
    PasswordRules passwordRules,
    IOptions<LocalAccountOptions> local,
    IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Token { get; set; }

    [BindProperty]
    public AcceptRegisterInput Input { get; set; } = new();

    public InvitationDetails? Invitation { get; private set; }

    /// <summary>The signed-in user, if any.</summary>
    public NabuUser? SignedInUser { get; private set; }

    /// <summary>True when the invited address already has an account (and nobody is signed in).</summary>
    public bool AccountExists { get; private set; }

    public PasswordRules PasswordRules => passwordRules;

    public bool LocalAccountsEnabled => local.Value.Enabled;

    public bool EmailMatches => SignedInUser is not null && Invitation is not null
        && string.Equals(SignedInUser.NormalizedEmail, Invitation.NormalizedEmail, StringComparison.Ordinal);

    public string ReturnUrl => Url.Page("/Invitations/Accept", new { token = Token }) ?? "/";

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostAcceptAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        if (Invitation is not { State: InvitationState.Pending } || SignedInUser is null)
        {
            return Page();
        }

        var result = await workspaces.AcceptInvitationAsync(Invitation.Id, SignedInUser, cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddModelError(string.Empty, result.Error!);
            return Page();
        }

        current.Prefer(result.Value);
        TempData["StatusMessage"] = l["You joined {0}.", Invitation.WorkspaceName].Value;
        return RedirectToPage("/Index");
    }

    public async Task<IActionResult> OnPostRegisterAsync(CancellationToken cancellationToken)
    {
        if (!LocalAccountsEnabled)
        {
            // SEC-18: no password accounts on this server; accepting goes through Microsoft or another provider.
            return NotFound();
        }

        await LoadAsync(cancellationToken);
        if (Invitation is not { State: InvitationState.Pending } || SignedInUser is not null || AccountExists)
        {
            return Page();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await accounts.RegisterFromInvitationAsync(Invitation, Input.DisplayName, Input.Password, cancellationToken);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error);
            }

            return Page();
        }

        await signIn.SignInAsync(result.User!, isPersistent: false);
        current.Prefer(Invitation.WorkspaceId);
        TempData["StatusMessage"] = l["Welcome to {0}.", Invitation.WorkspaceName].Value;
        return RedirectToPage("/Index");
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        Invitation = await workspaces.FindInvitationAsync(Token, cancellationToken);
        if (Invitation is null)
        {
            return;
        }

        SignedInUser = User.Identity?.IsAuthenticated == true ? await users.GetUserAsync(User) : null;
        AccountExists = SignedInUser is null && await users.FindByEmailAsync(Invitation.Email) is not null;
    }
}

public sealed class AcceptRegisterInput
{
    [Required]
    [StringLength(NabuUser.DisplayNameMaxLength)]
    [Display(Name = "Your name")]
    public string DisplayName { get; set; } = string.Empty;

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
