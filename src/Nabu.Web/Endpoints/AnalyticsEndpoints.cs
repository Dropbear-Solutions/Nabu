using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Analytics;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// ANL-01 and ANL-02 (ADR 0063): how often a guide is read, for the people who can edit it (404 for a guide the caller
/// cannot see, 403 for a reader, SEC-15), over the last 7, 30 or 90 days. The members who read it are listed only in a
/// workspace that names readers, and only for people who manage the guide.
/// </summary>
internal static class AnalyticsEndpoints
{
    public static RouteGroupBuilder MapAnalyticsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/guides/{guideId:guid}/analytics", GuideAsync)
            .WithTags("Analytics")
            .RequireAuthorization(Policies.GuideEdit)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("GetGuideAnalytics")
            .WithSummary("Views and unique viewers of the guide over the last days (7, 30 or 90; 30 by default), day by day, with its views since it was first read; and, where the workspace names readers and the caller manages the guide, who read it.");
        return api;
    }

    private static async Task<Ok<GuideAnalyticsResponse>> GuideAsync(int? days, HttpContext context, AnalyticsReports reports, CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        context.Response.Headers.CacheControl = "no-store";
        var report = await reports.ForGuideAsync(access.Guide.Id, access.Guide.WorkspaceId, AnalyticsReports.PeriodOf(days), access.CanManage, cancellationToken);
        return TypedResults.Ok(new GuideAnalyticsResponse(
            report.Mode,
            report.Period,
            report.TotalViews,
            report.LastViewedUtc,
            report.Views,
            report.Visitors,
            report.Days,
            report.Readers));
    }
}

/// <summary>A guide's readings, as the API gives them; <see cref="Readers"/> is left out unless the caller may see it.</summary>
internal sealed record GuideAnalyticsResponse(
    AnalyticsMode Mode,
    int Days,
    long TotalViews,
    DateTime? LastViewedUtc,
    int Views,
    int UniqueViewers,
    IReadOnlyList<ViewDay> PerDay,
    IReadOnlyList<GuideReader>? Readers);
