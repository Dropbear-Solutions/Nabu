using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Analytics;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// ANL-01 and ANL-02 (ADR 0063; pages as guides, ADR 0074): how often a guide or a page is read, for the people who
/// can edit it (404 for one the caller cannot see, 403 for a reader, SEC-15), over the last 7, 30 or 90 days. The
/// members who read it are listed only in a workspace that names readers, and only for people who manage it.
/// </summary>
internal static class AnalyticsEndpoints
{
    public static RouteGroupBuilder MapAnalyticsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/guides/{guideId:guid}/analytics", ItemAsync)
            .WithTags("Analytics")
            .RequireAuthorization(Policies.GuideEdit)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("GetGuideAnalytics")
            .WithSummary("Views and unique viewers of the guide over the last days (7, 30 or 90; 30 by default), day by day, with its views since it was first read and how it was shown (all steps, step by step or text only); and, where the workspace names readers and the caller manages the guide, who read it.");
        api.MapGet("/pages/{pageId:guid}/analytics", ItemAsync)
            .WithTags("Analytics")
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesRead)
            .WithName("GetPageAnalytics")
            .WithSummary("Views and unique viewers of the page over the last days (7, 30 or 90; 30 by default), day by day, with its views since it was first read; and, where the workspace names readers and the caller manages the page, who read it. As for a guide.");
        return api;
    }

    private static async Task<Ok<ItemAnalyticsResponse>> ItemAsync(int? days, HttpContext context, AnalyticsReports reports, CancellationToken cancellationToken)
    {
        var access = context.GetItemAccess();
        context.Response.Headers.CacheControl = "no-store";
        var report = await reports.ForItemAsync(access.Item, access.WorkspaceId, AnalyticsReports.PeriodOf(days), access.CanManage, cancellationToken);
        return TypedResults.Ok(new ItemAnalyticsResponse(
            report.Mode,
            report.Period,
            report.TotalViews,
            report.LastViewedUtc,
            report.Views,
            report.Visitors,
            report.Days,
            report.Readers,
            report.Modes));
    }
}

/// <summary>
/// A guide's or a page's readings, as the API gives them; <see cref="Readers"/> is left out unless the caller may see
/// it. ANL-01 (ADR 0080): <see cref="ViewerModes"/>, for a guide, how it was shown in the period's readings that are kept.
/// </summary>
internal sealed record ItemAnalyticsResponse(
    AnalyticsMode Mode,
    int Days,
    long TotalViews,
    DateTime? LastViewedUtc,
    int Views,
    int UniqueViewers,
    IReadOnlyList<ViewDay> PerDay,
    IReadOnlyList<ItemReader>? Readers,
    IReadOnlyList<ModeViews>? ViewerModes);
