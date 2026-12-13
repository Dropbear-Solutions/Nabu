using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Nabu.Web.Accounts;

namespace Nabu.Web.Workspaces;

/// <summary>
/// USR-11 (ADR 0034): a link made with <c>asp-page</c>, <c>Url.Page</c> or <c>RedirectToPage</c> to a library or admin
/// page names the workspace of the request (the one in its address, a guide's own, or the current one) unless it names
/// one itself. Endpoint routing reuses route values only for links to the same page, so without this every link from
/// the navbar, a guide or another workspace page would have to name the workspace. With no workspace known (a visitor),
/// a link to the library goes to <c>/</c>. USR-07 (ADR 0025): a link to the library of a workspace where the person is a
/// Guest goes to their "Shared with you" page instead.
/// </summary>
internal sealed class WorkspaceUrlHelperFactory(IUrlHelperFactory inner) : IUrlHelperFactory
{
    public IUrlHelper GetUrlHelper(ActionContext context) => new WorkspaceUrlHelper(inner.GetUrlHelper(context));

    private sealed class WorkspaceUrlHelper(IUrlHelper inner) : IUrlHelper
    {
        public ActionContext ActionContext => inner.ActionContext;

        public string? Action(UrlActionContext actionContext) => inner.Action(actionContext);

        [return: NotNullIfNotNull(nameof(contentPath))]
        public string? Content(string? contentPath) => inner.Content(contentPath);

        public bool IsLocalUrl([NotNullWhen(true)] string? url) => inner.IsLocalUrl(url);

        public string? Link(string? routeName, object? values) => inner.Link(routeName, values);

        public string? RouteUrl(UrlRouteContext routeContext)
        {
            ArgumentNullException.ThrowIfNull(routeContext);
            var values = new RouteValueDictionary(routeContext.Values);
            var page = values.GetValueOrDefault("page") as string;
            if (!WorkspaceRoutes.IsWorkspacePage(page)
                || ActionContext.HttpContext.RequestServices.GetService<CurrentWorkspace>()?.Resolved is not { } session)
            {
                return inner.RouteUrl(routeContext);
            }

            var slug = values.GetValueOrDefault(WorkspaceRoutes.Slug) as string;
            var membership = slug is null ? session.Current : session.All.FirstOrDefault(m => string.Equals(m.Slug, slug, StringComparison.OrdinalIgnoreCase));
            var target = membership is null ? page : WorkspaceRoutes.HomeFor(page, membership.Role);
            if (slug is not null && target == page)
            {
                return inner.RouteUrl(routeContext);
            }

            values["page"] = target;
            values[WorkspaceRoutes.Slug] = slug ?? session.Slug;
            return inner.RouteUrl(new UrlRouteContext
            {
                RouteName = routeContext.RouteName,
                Values = values,
                Protocol = routeContext.Protocol,
                Host = routeContext.Host,
                Fragment = routeContext.Fragment,
            });
        }
    }
}

/// <summary>
/// USR-11: works out the request's workspace before a page's handler runs, so links on the page (and redirects from
/// it) can name it without waiting. The navigation asks for it on every page anyway, so this costs no extra query.
/// SEC-03 (ADR 0036): the library and the trash, which need no workspace policy, are entered only once two-factor
/// sign-in is set up when the workspace requires it (pages with a policy are turned away by its handler).
/// </summary>
internal sealed class WorkspacePageFilter : IAsyncPageFilter
{
    public async Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.HttpContext.User.FindUserId() is not null)
        {
            await context.HttpContext.RequestServices.GetRequiredService<CurrentWorkspace>().GetAsync(context.HttpContext.RequestAborted);
        }
    }

    public Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (WorkspaceRoutes.IsWorkspacePage(context.ActionDescriptor.ViewEnginePath)
            && context.HttpContext.RequestServices.GetRequiredService<CurrentWorkspace>().Resolved is { MustSetUpTwoFactor: true })
        {
            context.Result = new RedirectResult(TwoFactorRequirement.SetUpUrl(context.HttpContext.Request));
            return Task.CompletedTask;
        }

        return next();
    }
}
