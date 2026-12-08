using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Accounts;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// SEC-08 (ADR 0037): the person's personal access tokens for the API. A token is made with a name, scopes, a lifetime
/// and optionally one workspace; it is shown once, in the response to the form (never in an address, never cached).
/// Tokens are listed with their prefix, scopes, workspace and dates, and revoked here. Another person's token IDs
/// answer 404.
/// </summary>
public sealed class TokensModel(ApiTokenService tokens, WorkspaceService workspaces, RecentSignIn recent, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public TokenInput Input { get; set; } = new();

    public IReadOnlyList<PersonalTokenView> Tokens { get; private set; } = [];

    /// <summary>The workspaces a token can be limited to.</summary>
    public IReadOnlyList<MembershipInfo> Workspaces { get; private set; } = [];

    /// <summary>The token just made, shown once.</summary>
    public CreatedApiToken? Created { get; private set; }

    public int Working => Tokens.Count(t => t.State == ApiTokenState.Active);

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Input.Scopes = [ApiScopes.GuidesRead];
        await LoadAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Tokens"));
        }

        if (ModelState.IsValid)
        {
            var result = await tokens.CreatePersonalAsync(User.GetUserId(), Input.Name, Input.Scopes, Input.Days, Input.WorkspaceId, cancellationToken);
            if (result.Succeeded)
            {
                Created = result.Value;
                ModelState.Clear();
                Input = new TokenInput { Scopes = [ApiScopes.GuidesRead] };
            }
            else
            {
                ModelState.AddModelError(string.Empty, result.Error!);
            }
        }

        await LoadAsync(cancellationToken);

        // The token is in this response only.
        Response.Headers.CacheControl = "no-store";
        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await tokens.RevokePersonalAsync(User.GetUserId(), id, cancellationToken))
        {
            return NotFound();
        }

        TempData["StatusMessage"] = l["The token is revoked. Whatever still uses it can no longer reach the API."].Value;
        return RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        Tokens = await tokens.ListPersonalAsync(userId, cancellationToken);
        Workspaces = await workspaces.GetMembershipsAsync(userId, cancellationToken);
    }
}

public sealed class TokenInput
{
    [Required]
    [StringLength(ApiToken.NameMaxLength)]
    [Display(Name = "Name")]
    public string Name { get; set; } = string.Empty;

    public List<string> Scopes { get; set; } = [];

    [Display(Name = "Expires after")]
    public int Days { get; set; } = 90;

    [Display(Name = "Workspace")]
    public Guid? WorkspaceId { get; set; }
}
