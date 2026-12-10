using Microsoft.AspNetCore.Authentication;
using Nabu.Core.Workspaces;
using Nabu.Web.Accounts;

namespace Nabu.Web.Workspaces;

/// <summary>
/// USR-11 (ADR 0034): runs before authorisation, for library and admin pages only. Under <c>/w/{slug}</c> the slug
/// names the workspace: someone who is not an active member of it gets 404, as for anything they cannot see, and for a
/// member it becomes their current workspace. An old address (<c>/</c>, <c>/trash</c>, <c>/Workspace/…</c>) redirects
/// to the same page of the current workspace, with the same query string. Visitors are asked to sign in first.
/// </summary>
internal sealed class WorkspaceAddressMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, CurrentWorkspace current, LinkGenerator links)
    {
        var address = context.GetEndpoint()?.Metadata.GetMetadata<WorkspaceAddress>();
        if (address is null)
        {
            await next(context);
            return;
        }

        if (context.User.FindUserId() is null)
        {
            // An old address goes on as before (the home page offers sign-in or set-up, the others ask for it); a
            // workspace's address asks to sign in, and the person comes back to it.
            if (address.Legacy)
            {
                await next(context);
            }
            else
            {
                await context.ChallengeAsync();
            }

            return;
        }

        var session = await current.GetAsync(context.RequestAborted);
        if (address.Legacy)
        {
            // USR-07: a Guest's home is "Shared with you" (signing in ends at /, so this is where they land).
            var values = new RouteValueDictionary(context.Request.RouteValues) { [WorkspaceRoutes.Slug] = session?.Slug };
            values["page"] = WorkspaceRoutes.HomeFor(values.GetValueOrDefault("page") as string, session?.Role ?? WorkspaceRole.Viewer);
            if (session is not null
                && links.GetPathByRouteValues(context, routeName: null, values) is { } path)
            {
                // Temporary: where it leads depends on the person's current workspace.
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Redirect(path + context.Request.QueryString.ToUriComponent());
                return;
            }

            // Someone in no workspace: the home page says so.
            await next(context);
            return;
        }

        if (session is null)
        {
            // The status page shown instead works out their own current workspace for its navigation.
            current.Forget();
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        current.Remember(session.WorkspaceId);
        await next(context);
    }
}
