using Nabu.Core.Analytics;
using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Analytics;
using Nabu.Web.Pages.Guides;

namespace Nabu.Web.Analytics;

/// <summary>ANL-01 (ADR 0063): a reading of a guide or (ADR 0074) a page as this request shows it.</summary>
internal static class ViewRequests
{
    /// <summary>
    /// A reading of the guide, shown in <paramref name="mode"/> (ANL-01, ADR 0080); see
    /// <see cref="From(HttpContext, ItemRef, Guid, Guid, Guid?, ViewSource)"/>.
    /// </summary>
    public static ViewRequest? From(HttpContext context, Guide guide, Guid? userId, ViewSource source, GuideMode mode)
    {
        ArgumentNullException.ThrowIfNull(guide);
        return From(context, ItemRef.Guide(guide.Id), guide.WorkspaceId, guide.OwnerId, userId, source) is { } view
            ? view with { Mode = GuideModes.ToViewerMode(mode) }
            : null;
    }

    /// <summary>ADR 0074: a reading of the page, as of a guide.</summary>
    public static ViewRequest? From(HttpContext context, Page page, Guid? userId, ViewSource source)
    {
        ArgumentNullException.ThrowIfNull(page);
        return From(context, ItemRef.Page(page.Id), page.WorkspaceId, page.OwnerId, userId, source);
    }

    /// <summary>
    /// The reading, or null for a request that is not someone reading the page: anything but a GET (a HEAD, a form
    /// sent back) or a page the browser fetched ahead of time (<c>Sec-Purpose: prefetch</c> and its older names).
    /// </summary>
    public static ViewRequest? From(HttpContext context, ItemRef item, Guid workspaceId, Guid ownerId, Guid? userId, ViewSource source)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method))
        {
            return null;
        }

        var prefetch = Says(request, "Sec-Purpose", "prefetch") || Says(request, "Purpose", "prefetch") || Says(request, "X-Purpose", "preview")
            || Says(request, "X-Moz", "prefetch");
        return new ViewRequest(
            item,
            workspaceId,
            ownerId,
            userId,
            source,
            context.Connection.RemoteIpAddress?.ToString(),
            request.Headers.UserAgent.ToString(),
            prefetch);
    }

    private static bool Says(HttpRequest request, string header, string value) =>
        request.Headers.TryGetValue(header, out var values) && values.Any(v => v?.Contains(value, StringComparison.OrdinalIgnoreCase) == true);
}
