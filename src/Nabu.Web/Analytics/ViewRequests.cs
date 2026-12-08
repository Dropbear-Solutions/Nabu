using Nabu.Core.Analytics;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Analytics;

namespace Nabu.Web.Analytics;

/// <summary>ANL-01 (ADR 0063): a reading of a guide as this request shows it.</summary>
internal static class ViewRequests
{
    /// <summary>
    /// The reading, or null for a request that is not someone reading the page: anything but a GET (a HEAD, a form
    /// sent back) or a page the browser fetched ahead of time (<c>Sec-Purpose: prefetch</c> and its older names).
    /// </summary>
    public static ViewRequest? From(HttpContext context, Guide guide, Guid? userId, ViewSource source)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(guide);
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method))
        {
            return null;
        }

        var prefetch = Says(request, "Sec-Purpose", "prefetch") || Says(request, "Purpose", "prefetch") || Says(request, "X-Purpose", "preview")
            || Says(request, "X-Moz", "prefetch");
        return new ViewRequest(
            guide.Id,
            guide.WorkspaceId,
            guide.OwnerId,
            userId,
            source,
            context.Connection.RemoteIpAddress?.ToString(),
            request.Headers.UserAgent.ToString(),
            prefetch);
    }

    private static bool Says(HttpRequest request, string header, string value) =>
        request.Headers.TryGetValue(header, out var values) && values.Any(v => v?.Contains(value, StringComparison.OrdinalIgnoreCase) == true);
}
