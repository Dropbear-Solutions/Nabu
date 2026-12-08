using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Privacy;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// PRV-07 (ADR 0043): the end of a guide's redaction review. Until then, people who can edit the guide can keep or
/// remove what the detectors blurred and move or remove their own blurs; finishing the review draws all of it into the
/// screenshots for good. Publishing the guide does the same, and so does the workspace's review time running out.
/// </summary>
internal static class RedactionEndpoints
{
    public static RouteGroupBuilder MapRedactionEndpoints(this RouteGroupBuilder api)
    {
        var redactions = api.MapGroup("/guides/{guideId:guid}/redactions").WithTags("Guides")
            .RequireAuthorization(Policies.GuideEdit)
            .RequireApiScope(ApiScopes.GuidesWrite);
        redactions.MapPost("/finish", FinishAsync)
            .WithName("FinishRedactionReview")
            .WithSummary("Ends the redaction review of the guide's screenshots: what is blurred in them is drawn into them for good, in the background. Answers with how many screenshots that is; their steps then show no blurs or redactions as layers.");
        return api;
    }

    private static async Task<Accepted<FinishReviewResponse>> FinishAsync(
        HttpContext context,
        RedactionReviewService reviews,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var steps = await reviews.FinishReviewAsync(access.Guide.Id, access.Guide.Title, access.Guide.WorkspaceId, access.UserId, cancellationToken);
        return TypedResults.Accepted((string?)null, new FinishReviewResponse(steps));
    }
}

/// <summary>How many screenshots are being flattened.</summary>
internal sealed record FinishReviewResponse(int Steps);
