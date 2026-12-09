using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// COL-04 (ADR 0058): reviews of a guide whose folder requires approvals, for the people who can edit it (404 for a
/// guide the caller cannot see, 403 for a reader, SEC-15). Sending the guide for review, the reviewers' decisions (the
/// last approval it needs publishes it for readers), withdrawing, and where the guide stands. ADR 0074: the same routes
/// under <c>/pages/{pageId}/reviews</c> review pages, through the same code.
/// </summary>
internal static class ReviewEndpoints
{
    public static RouteGroupBuilder MapReviewEndpoints(this RouteGroupBuilder api)
    {
        Map(api.MapGroup("/guides/{guideId:guid}/reviews").WithTags("Reviews").RequireAuthorization(Policies.GuideEdit), "Guide", "guide", ApiScopes.GuidesRead, ApiScopes.GuidesWrite);
        Map(api.MapGroup("/pages/{pageId:guid}/reviews").WithTags("Reviews").RequireAuthorization(Policies.PageEdit), "Page", "page", ApiScopes.PagesRead, ApiScopes.PagesWrite);
        return api;
    }

    private static void Map(RouteGroupBuilder reviews, string kind, string noun, string read, string write)
    {
        reviews.MapGet("/current", StateAsync)
            .RequireApiScope(read)
            .WithName($"Get{kind}ApprovalState")
            .WithSummary($"How many approvals the {noun}'s folders require, the version its readers get and since when, the open review with its reviewers' decisions, and the last review closed.");
        reviews.MapGet("/candidates", CandidatesAsync)
            .RequireApiScope(read)
            .WithName(kind == "Guide" ? "ListReviewerCandidates" : $"List{kind}ReviewerCandidates")
            .WithSummary($"People who could review the {noun} (those who can edit it, except the caller) whose name or email address matches q.");
        reviews.MapPost("/", RequestAsync)
            .RequireApiScope(write)
            .WithName($"Request{kind}Review")
            .WithSummary(kind == "Guide"
                ? "Sends the guide as it is (what is blurred drawn into its screenshots) for review to reviewerIds, with an optional message. Needs at least as many reviewers as the folder requires approvals; replaces an open review."
                : $"Sends the {noun} as it is for review to reviewerIds, with an optional message. Needs at least as many reviewers as the folder requires approvals; replaces an open review.");
        reviews.MapPost("/{reviewId:guid}/approve", (Guid reviewId, DecisionRequest request, HttpContext context, ReviewService service, IStringLocalizer<SharedResource> l, CancellationToken cancellationToken) =>
                DecideAsync(reviewId, ReviewDecision.Approved, request, context, service, l, cancellationToken))
            .RequireApiScope(write)
            .WithName($"Approve{kind}Review")
            .WithSummary($"A named reviewer approves the version under review. The approval that brings the count to what the review requires publishes that version for the {noun}'s readers.");
        reviews.MapPost("/{reviewId:guid}/request-changes", (Guid reviewId, DecisionRequest request, HttpContext context, ReviewService service, IStringLocalizer<SharedResource> l, CancellationToken cancellationToken) =>
                DecideAsync(reviewId, ReviewDecision.ChangesRequested, request, context, service, l, cancellationToken))
            .RequireApiScope(write)
            .WithName($"Request{kind}Changes")
            .WithSummary("A named reviewer asks for changes, with an optional comment; this closes the review.");
        reviews.MapPost("/{reviewId:guid}/withdraw", WithdrawAsync)
            .RequireApiScope(write)
            .WithName($"Withdraw{kind}Review")
            .WithSummary("Takes the open review back.");
    }

    /// <summary>The guide or page the route is about, as the policy found it.</summary>
    private static IItemAccess AccessOf(HttpContext context) =>
        context.Features.Get<PageAccessFeature>()?.Access is { } page ? page : context.GetGuideAccess();

    /// <summary>The status and row version of the guide or page, for the editor.</summary>
    private static (GuideStatus Status, byte[] RowVersion) RowOf(IItemAccess access) => access switch
    {
        PageAccess page => (page.Page.Status, page.Page.RowVersion),
        GuideAccess guide => (guide.Guide.Status, guide.Guide.RowVersion),
        _ => throw new ArgumentException("Guides and pages are reviewed.", nameof(access)),
    };

    private static async Task<Ok<ApprovalStateResponse>> StateAsync(HttpContext context, ReviewService service, CancellationToken cancellationToken)
    {
        var access = AccessOf(context);
        var state = await service.StateAsync(access, cancellationToken);
        var (status, rowVersion) = RowOf(access);
        return TypedResults.Ok(new ApprovalStateResponse(
            state.RequiredApprovals,
            state.PublishedNumber,
            state.PublishedUtc,
            state.Open is null ? null : ReviewResponse.From(state.Open, access.UserId),
            state.LastClosed is null ? null : ReviewResponse.From(state.LastClosed, access.UserId),
            status,
            Convert.ToBase64String(rowVersion)));
    }

    private static async Task<Ok<IReadOnlyList<ReviewerCandidate>>> CandidatesAsync(string? q, HttpContext context, ReviewService service, CancellationToken cancellationToken) =>
        TypedResults.Ok(await service.CandidatesAsync(AccessOf(context), q, cancellationToken));

    private static async Task<Results<Created<ReviewChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> RequestAsync(
        RequestReviewRequest request,
        HttpContext context,
        ReviewService service,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = AccessOf(context);
        var result = await service.RequestAsync(access, request.ReviewerIds ?? [], request.Message, cancellationToken);
        return result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Created($"/api/v1/{(access.Item.Type == ItemType.Page ? "pages" : "guides")}/{access.Item.Id}/reviews/current", ToResponse(result)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            _ => Invalid(result.Error!, "reviewerIds"),
        };
    }

    private static async Task<Results<Ok<ReviewChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> DecideAsync(
        Guid reviewId,
        ReviewDecision decision,
        DecisionRequest request,
        HttpContext context,
        ReviewService service,
        IStringLocalizer l,
        CancellationToken cancellationToken)
    {
        var result = await service.DecideAsync(AccessOf(context), reviewId, decision, request.Comment, cancellationToken);
        return Answer(result, l);
    }

    private static async Task<Results<Ok<ReviewChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> WithdrawAsync(
        Guid reviewId,
        HttpContext context,
        ReviewService service,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken) =>
        Answer(await service.WithdrawAsync(AccessOf(context), reviewId, cancellationToken), l);

    private static Results<Ok<ReviewChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>> Answer(ReviewResult result, IStringLocalizer l) =>
        result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Ok(ToResponse(result)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            _ => Invalid(result.Error!),
        };

    private static ReviewChangeResponse ToResponse(ReviewResult result) => new(
        result.ReviewId,
        result.Published,
        result.Status,
        result.GuideRowVersion is { } rowVersion ? Convert.ToBase64String(rowVersion) : null);

    private static ProblemDetails Conflict(string detail, IStringLocalizer l) => new()
    {
        Status = StatusCodes.Status409Conflict,
        Title = l["Someone else changed this in the meantime."],
        Detail = detail,
    };

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

/// <summary>COL-04: who should review the guide (people who can edit it), and a note for them.</summary>
internal sealed record RequestReviewRequest(IReadOnlyList<Guid>? ReviewerIds, string? Message);

/// <summary>COL-04: what a reviewer writes with their decision.</summary>
internal sealed record DecisionRequest(string? Comment);

/// <summary>
/// COL-04: what a review command did: the review, whether it published a version, and the guide's status and row
/// version when they changed (the editor keeps them, so its next save is not a conflict).
/// </summary>
internal sealed record ReviewChangeResponse(Guid? ReviewId, bool Published, GuideStatus? Status, string? RowVersion);

internal sealed record ReviewerResponse(Guid UserId, string Name, ReviewDecision? Decision, DateTime? DecidedUtc, string? Comment);

/// <summary>A review; <c>youReview</c> says whether the caller is one of its reviewers.</summary>
internal sealed record ReviewResponse(
    Guid Id,
    int VersionNumber,
    GuideReviewState State,
    Guid? RequestedById,
    string? RequestedByName,
    DateTime RequestedUtc,
    int RequiredApprovals,
    int Approvals,
    string? Message,
    DateTime? ClosedUtc,
    bool YouReview,
    IReadOnlyList<ReviewerResponse> Reviewers)
{
    public static ReviewResponse From(ReviewView review, Guid userId) => new(
        review.Id,
        review.VersionNumber,
        review.State,
        review.RequestedById,
        review.RequestedByName,
        review.RequestedUtc,
        review.RequiredApprovals,
        review.Approvals,
        review.Message,
        review.ClosedUtc,
        review.Reviewers.Any(r => r.UserId == userId),
        [.. review.Reviewers.Select(r => new ReviewerResponse(r.UserId, r.Name, r.Decision, r.DecidedUtc, r.Comment))]);
}

/// <summary>
/// COL-04: where a guide stands. <c>requiredApprovals</c> is 0 when its folders require none; <c>publishedNumber</c>
/// is the version its readers get.
/// </summary>
internal sealed record ApprovalStateResponse(
    int RequiredApprovals,
    int? PublishedNumber,
    DateTime? PublishedUtc,
    ReviewResponse? Open,
    ReviewResponse? LastClosed,
    GuideStatus Status,
    string RowVersion);
