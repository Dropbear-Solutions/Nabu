using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Nabu.Core.Workspaces;

namespace Nabu.Web.Workspaces;

/// <summary>
/// USR-11 (ADR 0034): the addresses of library and admin pages. The library is at <c>/w/{slug}</c>, the trash at
/// <c>/w/{slug}/trash</c> and each page of the Workspace folder at <c>/w/{slug}/{page}</c> (members, settings, tags,
/// teams). Guide, editor and share-link addresses name their guide and do not change.
/// </summary>
public static class WorkspaceRoutes
{
    /// <summary>The route value that names the workspace in a library or admin address.</summary>
    public const string Slug = "slug";

    /// <summary>The first segment of every workspace address.</summary>
    public const string Prefix = "w";

    private const string AdminFolder = "/Workspace/";

    /// <summary>The library, at <c>/w/{slug}</c>.</summary>
    public const string LibraryPage = "/Index";

    /// <summary>USR-07 (ADR 0025): a Guest's home, at <c>/w/{slug}/shared</c>, instead of the library.</summary>
    public const string SharedPage = "/SharedWithYou";

    /// <summary>Whether a page, by its path (such as <c>/Trash</c>), lives under a workspace's address.</summary>
    public static bool IsWorkspacePage(string? page) =>
        page is LibraryPage or "/Trash" or SharedPage || page?.StartsWith(AdminFolder, StringComparison.Ordinal) == true;

    /// <summary>
    /// USR-07 (ADR 0025): the page a link to <paramref name="page"/> leads someone with <paramref name="role"/> to. A
    /// Guest has no library: links to it (the navbar, the workspace switcher, after signing in) open "Shared with you".
    /// </summary>
    public static string? HomeFor(string? page, WorkspaceRole role) =>
        page == LibraryPage && role == WorkspaceRole.Guest ? SharedPage : page;

    /// <summary>The slug in this request's address, when it is a library or admin page under <c>/w/{slug}</c>.</summary>
    public static string? SlugInAddress(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetEndpoint()?.Metadata.GetMetadata<WorkspaceAddress>() is { Legacy: false } ? context.GetRouteValue(Slug) as string : null;
    }

    /// <summary>A page's route moved under its workspace: <c>Workspace/Members</c> becomes <c>w/{slug}/members</c>.</summary>
    public static string Move(string? template)
    {
        var segments = (template ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segments.Count > 0 && string.Equals(segments[0], AdminFolder.Trim('/'), StringComparison.OrdinalIgnoreCase))
        {
            segments.RemoveAt(0);
        }

        return string.Join('/', [Prefix, "{" + Slug + "}", .. segments.Select(s => s.Contains('{', StringComparison.Ordinal) ? s : s.ToLowerInvariant())]);
    }
}

/// <summary>USR-11: endpoint metadata of the library and admin pages, at their address under a workspace or their old one.</summary>
public sealed class WorkspaceAddress
{
    private WorkspaceAddress(bool legacy) => Legacy = legacy;

    /// <summary>The page under <c>/w/{slug}</c>.</summary>
    public static WorkspaceAddress InWorkspace { get; } = new(legacy: false);

    /// <summary>The page's address from before workspaces had addresses, which redirects (GET and HEAD only).</summary>
    public static WorkspaceAddress Old { get; } = new(legacy: true);

    public bool Legacy { get; }
}

/// <summary>
/// USR-11 (ADR 0034): moves the library and admin pages under <c>/w/{slug}</c>, in one place rather than in each page's
/// <c>@page</c> line, so new pages of the Workspace folder move too. The old address of each page stays, for GET and
/// HEAD only, and <see cref="WorkspaceAddressMiddleware"/> redirects it. Links go to the new address; only the home
/// page's old address (<c>/</c>) remains a link, for people with no workspace to name (visitors, or someone no longer
/// in any workspace).
/// </summary>
internal sealed class WorkspaceRouteConvention : IPageRouteModelConvention
{
    public void Apply(PageRouteModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.AreaName is not null || !WorkspaceRoutes.IsWorkspacePage(model.ViewEnginePath))
        {
            return;
        }

        foreach (var old in model.Selectors.ToList())
        {
            var route = old.AttributeRouteModel
                ?? throw new InvalidOperationException($"The page {model.ViewEnginePath} has no route to move under its workspace.");
            if (!route.SuppressLinkGeneration)
            {
                var moved = new SelectorModel(old) { AttributeRouteModel = new AttributeRouteModel(route) { Template = WorkspaceRoutes.Move(route.Template) } };
                moved.EndpointMetadata.Add(WorkspaceAddress.InWorkspace);
                model.Selectors.Add(moved);
            }

            // Links are made to the new address first; the home page's old one is left for when no workspace is known.
            route.SuppressLinkGeneration = !string.IsNullOrEmpty(route.Template);
            route.Order = 1;
            old.EndpointMetadata.Add(new HttpMethodMetadata([HttpMethods.Get, HttpMethods.Head]));
            old.EndpointMetadata.Add(WorkspaceAddress.Old);
        }
    }
}
