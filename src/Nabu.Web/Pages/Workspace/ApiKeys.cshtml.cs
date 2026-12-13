using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// SEC-08 (ADR 0037): the workspace's API keys, for Owners and Admins (see the /Workspace folder policy), at
/// <c>/w/{slug}/apikeys</c>. A key is made with a name, a role (Viewer, Editor or Admin), scopes and a lifetime (or none); it
/// is shown once, in the response to the form. Each key acts as its own service account, listed here rather than with
/// the members. Revoking a key stops it at once; deleting it also removes its membership and the access it was given.
/// A key of another workspace answers 404.
/// </summary>
public sealed class ApiKeysModel(CurrentWorkspace current, ApiTokenService tokens, RecentSignIn recent, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>The <see cref="KeyInput.Days"/> value of a key that never expires.</summary>
    public const int Never = 0;

    [BindProperty]
    public KeyInput Input { get; set; } = new();

    public WorkspaceSession Session { get; private set; } = null!;

    public IReadOnlyList<ApiKeyView> Keys { get; private set; } = [];

    /// <summary>The key just made, shown once.</summary>
    public CreatedApiToken? Created { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        Input.Scopes = [ApiScopes.GuidesRead];
        return Page();
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Workspace/ApiKeys"));
        }

        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        if (ModelState.IsValid)
        {
            var (outcome, error, key) = await tokens.CreateKeyAsync(
                Session.WorkspaceId, Session.UserId, Input.Name, Input.Role, Input.Scopes, Input.Days == Never ? null : Input.Days, cancellationToken);
            if (outcome == ApiKeyOutcome.Done)
            {
                Created = key;
                ModelState.Clear();
                Input = new KeyInput { Scopes = [ApiScopes.GuidesRead] };
                await LoadAsync(cancellationToken);
            }
            else
            {
                ModelState.AddModelError(string.Empty, error!);
            }
        }

        // The key is in this response only.
        Response.Headers.CacheControl = "no-store";
        return Page();
    }

    public Task<IActionResult> OnPostRevokeAsync(Guid id, CancellationToken cancellationToken) =>
        RunAsync(session => tokens.RevokeKeyAsync(session.WorkspaceId, session.UserId, id, cancellationToken), l["The API key is revoked. Whatever still uses it can no longer reach the API."], cancellationToken);

    public Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken cancellationToken) =>
        RunAsync(session => tokens.DeleteKeyAsync(session.WorkspaceId, session.UserId, id, cancellationToken), l["The API key is deleted, with the access it was given."], cancellationToken);

    private async Task<IActionResult> RunAsync(Func<WorkspaceSession, Task<(ApiKeyOutcome Outcome, string? Error)>> command, string success, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var (outcome, error) = await command(session);
        if (outcome == ApiKeyOutcome.NotFound)
        {
            return NotFound();
        }

        TempData[outcome == ApiKeyOutcome.Done ? "StatusMessage" : "ErrorMessage"] = outcome == ApiKeyOutcome.Done ? success : error;
        return RedirectToPage();
    }

    private async Task<bool> LoadAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return false;
        }

        Session = session;
        Keys = await tokens.ListKeysAsync(session.WorkspaceId, cancellationToken);
        return true;
    }
}

public sealed class KeyInput
{
    [Required]
    [StringLength(ApiToken.NameMaxLength)]
    [Display(Name = "Name")]
    public string Name { get; set; } = string.Empty;

    [Display(Name = "Role")]
    public WorkspaceRole Role { get; set; } = WorkspaceRole.Viewer;

    public List<string> Scopes { get; set; } = [];

    /// <summary>Days until it expires, or <see cref="ApiKeysModel.Never"/>.</summary>
    [Display(Name = "Expires after")]
    public int Days { get; set; } = 365;
}
