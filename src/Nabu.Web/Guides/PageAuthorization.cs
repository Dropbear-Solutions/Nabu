using Microsoft.AspNetCore.Authorization;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Accounts;

namespace Nabu.Web.Guides;

/// <summary>PAG-01 (ADR 0059): requires at least <see cref="Minimum"/> on the page in the <c>{pageId}</c> route value.</summary>
public sealed class PagePermissionRequirement(AccessLevel minimum) : IAuthorizationRequirement
{
    public const string RouteValue = "pageId";

    public AccessLevel Minimum { get; } = minimum;
}

/// <summary>The page access worked out for this request, shared by the handler and the endpoint.</summary>
internal sealed record PageAccessFeature(PageAccess? Access);

/// <summary>
/// PAG-01: the one authorisation handler for every page endpoint and page, as <see cref="GuidePermissionHandler"/> is
/// for guides: membership of the page's workspace and the person's level on the page (ADR 0025).
/// </summary>
internal sealed class PagePermissionHandler(IPermissionService permissions, Workspaces.CurrentWorkspace current) : AuthorizationHandler<PagePermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PagePermissionRequirement requirement)
    {
        if (context.Resource is not HttpContext http || context.User.FindUserId() is not { } userId)
        {
            return;
        }

        var feature = http.Features.Get<PageAccessFeature>();
        if (feature is null)
        {
            var pageId = http.GetRouteValue(PagePermissionRequirement.RouteValue)?.ToString();
            feature = new PageAccessFeature(Guid.TryParse(pageId, out var id) ? await permissions.FindPageAsync(id, userId, http.RequestAborted) : null);
            http.Features.Set(feature);
        }

        if (feature.Access is { } granted && granted.UserId == userId && granted.Level >= requirement.Minimum)
        {
            if (await current.MustSetUpTwoFactorAsync(granted.Page.WorkspaceId, http.RequestAborted))
            {
                TwoFactorRequirement.Fail(context, this);
                return;
            }

            context.Succeed(requirement);
        }
    }
}

internal static class PageAccessHttpContextExtensions
{
    /// <summary>The page this request was authorised for. Only valid on endpoints that require a page policy.</summary>
    public static PageAccess GetPageAccess(this HttpContext context) =>
        context.Features.Get<PageAccessFeature>()?.Access
        ?? throw new InvalidOperationException("This endpoint does not require a page policy.");

    /// <summary>
    /// ADR 0074: the guide or page this request was authorised for, on endpoints that serve both (comments, reviews).
    /// Only valid on endpoints that require a guide or a page policy.
    /// </summary>
    public static IItemAccess GetItemAccess(this HttpContext context) =>
        context.Features.Get<PageAccessFeature>()?.Access is { } page ? page : context.GetGuideAccess();
}
