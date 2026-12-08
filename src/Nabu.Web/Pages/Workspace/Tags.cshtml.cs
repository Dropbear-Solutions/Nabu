using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Library;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>LIB-04: admins see every tag of the workspace with how many guides carry it, and rename or delete tags.</summary>
public sealed class TagsModel(CurrentWorkspace current, TagService tags, IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<TagView> Tags { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        Tags = await tags.ListAsync(session.WorkspaceId, cancellationToken);
        return Page();
    }

    /// <summary>Saves a tag's name and colour.</summary>
    public async Task<IActionResult> OnPostRenameAsync(Guid id, string? name, string? colour, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await tags.RenameAsync(session.WorkspaceId, session.UserId, session.Role, id, name, cancellationToken);
        if (result.Succeeded && colour is not null)
        {
            result = await tags.SetColourAsync(session.WorkspaceId, session.Role, id, colour, cancellationToken);
        }

        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Tag saved."].Value : result.Error;
        return RedirectToPage();
    }

    /// <summary>LIB-04: the name of each tag colour, as the select shows it.</summary>
    public string ColourName(string colour) => colour switch
    {
        "blue" => l["Blue"],
        "indigo" => l["Indigo"],
        "purple" => l["Purple"],
        "pink" => l["Pink"],
        "red" => l["Red"],
        "orange" => l["Orange"],
        "yellow" => l["Yellow"],
        "green" => l["Green"],
        "teal" => l["Teal"],
        "cyan" => l["Cyan"],
        _ => l["Grey"],
    };

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await tags.DeleteAsync(session.WorkspaceId, session.UserId, session.Role, id, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Tag deleted."].Value : result.Error;
        return RedirectToPage();
    }
}
