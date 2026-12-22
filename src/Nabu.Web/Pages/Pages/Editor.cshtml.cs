using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Endpoints;
using Nabu.Web.Guides;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Pages;

/// <summary>
/// PAG-01 to PAG-05 (ADR 0059): the page editor. Only people who can edit the page reach it (404 for a page they cannot
/// see, 403 for one they can only read). The page carries its blocks as JSON in the same shape as
/// <c>GET /api/v1/pages/{id}</c>, with the titles of the guides on it that the editor can see;
/// <c>wwwroot/js/pages/page-editor.js</c> builds the editor and saves every change through the page API.
/// </summary>
[Authorize(Policy = Policies.PageEdit)]
[HoneyTraps.OpensItem] // SEC-20
public sealed class EditorModel(PageService pages, IPermissionService permissions, NabuDbContext db, IOptions<JsonOptions> jsonOptions, IOptions<PageOptions> options, Nabu.Infrastructure.Guides.ApprovalPolicy approvals) : PageModel
{
    public PageAccess Access { get; private set; } = null!;

    /// <summary>LIB-04 (ADR 0074): the page's tags for the tag box, as JSON.</summary>
    public string TagsJson { get; private set; } = "[]";

    /// <summary>LIB-04: Editors and above make new tags by typing a new name.</summary>
    public bool CanCreateTags => Nabu.Core.Workspaces.WorkspacePermissions.CanRecord(Access.Role);

    /// <summary>The page for the editor script, as JSON that is safe inside a script element.</summary>
    public string DataJson { get; private set; } = "{}";

    /// <summary>COL-04 (ADR 0074): how many approvals the page's folder requires (0: none, the status is the editor's).</summary>
    public int RequiredApprovals { get; private set; }

    public PageOptions Limits => options.Value;

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetPageAccess();
        var page = Access.Page;
        var blocks = await pages.BlocksAsync(page.Id, cancellationToken);
        var (tags, _) = await pages.TagsAndFavouriteAsync(Access, cancellationToken);
        RequiredApprovals = await approvals.RequiredForFolderAsync(Access.Page.FolderId, cancellationToken);
        TagsJson = System.Text.Json.JsonSerializer.Serialize(tags.Select(t => new { id = t.Id, name = t.Name, colour = t.Colour ?? "grey" }));

        // PAG-03: the titles of the guides on the page, for those the editor can see; the others are named as unavailable.
        var guideIds = blocks.Where(b => b.GuideId is not null).Select(b => b.GuideId!.Value).Distinct().ToList();
        var guides = await db.Guides.AsNoTracking()
            .Where(g => guideIds.Contains(g.Id) && g.WorkspaceId == page.WorkspaceId && g.DeletedUtc == null)
            .Select(g => new { g.Id, g.Title })
            .ToListAsync(cancellationToken);
        var titles = new Dictionary<Guid, string>();
        foreach (var guide in guides)
        {
            if (await permissions.GetLevelAsync(Access.UserId, ItemRef.Guide(guide.Id), cancellationToken) >= AccessLevel.View)
            {
                titles[guide.Id] = guide.Title;
            }
        }

        var data = new EditorData(
            page.Id,
            page.Title,
            Convert.ToBase64String(page.RowVersion),
            [.. blocks.Select(b => PageEndpoints.ToBlockResponse(page.Id, b))],
            titles,
            Nabu.Core.Pages.Page.MaxBlocks,
            options.Value.MaxFileMegabytes,
            options.Value.MaxVideoMegabytes,
            options.Value.AllowExternalVideos);

        // Escapes <, > and &, so no text on the page can close the script element the JSON sits in (SEC-14).
        DataJson = HtmlJson.Serialize(data, jsonOptions.Value.SerializerOptions);

        // The editor changes the page as it is typed: never serve it from the back/forward cache or a proxy.
        Response.Headers.CacheControl = "no-store";
    }

    private sealed record EditorData(
        Guid Id,
        string Title,
        string RowVersion,
        IReadOnlyList<PageBlockResponse> Blocks,
        IReadOnlyDictionary<Guid, string> Guides,
        int MaxBlocks,
        int MaxFileMegabytes,
        int MaxVideoMegabytes,
        bool AllowExternalVideos);
}
