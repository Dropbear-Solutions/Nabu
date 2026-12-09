using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Nabu.Infrastructure.Comments;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// COL-01 to COL-03 (ADR 0040): comments on a guide and its steps. Reading needs View on the guide (404 otherwise, as
/// for the guide itself); adding, replying, mentioning and resolving need Comment; the service checks that only the
/// author edits and only the author or someone who manages the guide deletes.
/// </summary>
public static class CommentEndpoints
{
    public static RouteGroupBuilder MapCommentEndpoints(this RouteGroupBuilder api)
    {
        var comments = api.MapGroup("/guides/{guideId:guid}/comments").WithTags("Comments");
        comments.MapGet("/", ListAsync)
            .RequireAuthorization(Policies.GuideView)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListComments")
            .WithSummary("The guide's comment threads, oldest first: open ones (status=open, the default), resolved ones or all; optionally only those on one step.");
        comments.MapPost("/", AddAsync)
            .RequireAuthorization(Policies.GuideComment)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("AddComment")
            .WithSummary("Starts a thread on the guide or one of its steps, or replies in a thread (threadId), which reopens it if it was resolved. Mention people as @[Name](user:{id}); the answer lists those who cannot see the guide and so were not notified.");
        comments.MapGet("/mention-candidates", CandidatesAsync)
            .RequireAuthorization(Policies.GuideComment)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListMentionCandidates")
            .WithSummary("COL-02: people who can see the guide whose name or email address matches q; a member who cannot see it only when q is their whole email address (canSee false: a mention would not notify them). Empty for Guests.");
        comments.MapPatch("/{commentId:guid}", EditAsync)
            .RequireAuthorization(Policies.GuideComment)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("EditComment")
            .WithSummary("Its author changes a comment. People it now mentions for the first time are notified.");
        comments.MapDelete("/{commentId:guid}", DeleteAsync)
            .RequireAuthorization(Policies.GuideView)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("DeleteComment")
            .WithSummary("Its author, or someone who manages the guide, deletes a comment. A thread's first comment stays as \"deleted\" while it has replies.");
        comments.MapPost("/{commentId:guid}/resolve", (HttpContext context, Guid commentId, CommentService service, CancellationToken cancellationToken) => SetResolvedAsync(context, commentId, true, service, cancellationToken))
            .RequireAuthorization(Policies.GuideComment)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("ResolveCommentThread")
            .WithSummary("Resolves the thread that this comment starts.");
        comments.MapPost("/{commentId:guid}/reopen", (HttpContext context, Guid commentId, CommentService service, CancellationToken cancellationToken) => SetResolvedAsync(context, commentId, false, service, cancellationToken))
            .RequireAuthorization(Policies.GuideComment)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("ReopenCommentThread")
            .WithSummary("Reopens a resolved thread.");
        return api;
    }

    private static async Task<Ok<CommentListResponse>> ListAsync(
        HttpContext context,
        CommentService service,
        [FromQuery] string? status,
        [FromQuery] Guid? stepId,
        CancellationToken cancellationToken)
    {
        var filter = status?.ToLowerInvariant() switch
        {
            "resolved" => CommentStatusFilter.Resolved,
            "all" => CommentStatusFilter.All,
            _ => CommentStatusFilter.Open,
        };
        var list = await service.ListAsync(context.GetGuideAccess(), filter, stepId, cancellationToken);
        return TypedResults.Ok(CommentListResponse.From(list));
    }

    private static async Task<Results<Created<CommentSavedResponse>, NotFound, ProblemHttpResult>> AddAsync(
        HttpContext context,
        AddCommentRequest request,
        CommentService service,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var result = await service.AddAsync(access, request.Body, request.StepId, request.ThreadId, cancellationToken);
        return result.Outcome switch
        {
            CommentOutcome.Done => TypedResults.Created(
                $"/api/v1/guides/{access.Guide.Id}/comments/{result.Comment!.Id}",
                CommentSavedResponse.From(result)),
            CommentOutcome.NotFound => TypedResults.NotFound(),
            _ => Problem(result),
        };
    }

    private static async Task<Ok<IReadOnlyList<MentionCandidateResponse>>> CandidatesAsync(
        HttpContext context,
        CommentService service,
        [FromQuery] string? q,
        CancellationToken cancellationToken)
    {
        var candidates = await service.MentionCandidatesAsync(context.GetGuideAccess(), q, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<MentionCandidateResponse>>([.. candidates.Select(c => new MentionCandidateResponse(c.UserId, c.DisplayName, c.Email, c.CanSee))]);
    }

    private static async Task<Results<Ok<CommentSavedResponse>, NotFound, ProblemHttpResult>> EditAsync(
        HttpContext context,
        Guid commentId,
        EditCommentRequest request,
        CommentService service,
        CancellationToken cancellationToken)
    {
        var result = await service.EditAsync(context.GetGuideAccess(), commentId, request.Body, cancellationToken);
        return result.Outcome switch
        {
            CommentOutcome.Done => TypedResults.Ok(CommentSavedResponse.From(result)),
            CommentOutcome.NotFound => TypedResults.NotFound(),
            _ => Problem(result),
        };
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> DeleteAsync(
        HttpContext context,
        Guid commentId,
        CommentService service,
        CancellationToken cancellationToken)
    {
        var result = await service.DeleteAsync(context.GetGuideAccess(), commentId, cancellationToken);
        return result.Outcome switch
        {
            CommentOutcome.Done => TypedResults.NoContent(),
            CommentOutcome.NotFound => TypedResults.NotFound(),
            _ => Problem(result),
        };
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> SetResolvedAsync(
        HttpContext context,
        Guid commentId,
        bool resolved,
        CommentService service,
        CancellationToken cancellationToken)
    {
        var result = await service.SetResolvedAsync(context.GetGuideAccess(), commentId, resolved, cancellationToken);
        return result.Outcome switch
        {
            CommentOutcome.Done => TypedResults.NoContent(),
            CommentOutcome.NotFound => TypedResults.NotFound(),
            _ => Problem(result),
        };
    }

    private static ProblemHttpResult Problem(CommentResult result) => TypedResults.Problem(
        title: result.Error,
        statusCode: result.Outcome == CommentOutcome.Forbidden ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest);
}

public sealed record AddCommentRequest(string? Body, Guid? StepId, Guid? ThreadId);

public sealed record EditCommentRequest(string? Body);

public sealed record CommentPersonResponse(Guid Id, string DisplayName)
{
    public static CommentPersonResponse From(CommentPerson person) => new(person.Id, person.DisplayName);
}

/// <summary>A comment; <see cref="Html"/> is sanitised and safe to insert; <see cref="Source"/> is only for its author.</summary>
public sealed record CommentResponse(
    Guid Id,
    Guid? ThreadId,
    Guid? StepId,
    CommentPersonResponse Author,
    string Html,
    string? Source,
    DateTime CreatedUtc,
    DateTime? EditedUtc,
    bool Deleted,
    bool CanEdit,
    bool CanDelete)
{
    public static CommentResponse From(CommentView view) => new(
        view.Id,
        view.ThreadId,
        view.StepId,
        CommentPersonResponse.From(view.Author),
        view.Html,
        view.Source,
        DateTime.SpecifyKind(view.CreatedUtc, DateTimeKind.Utc),
        view.EditedUtc is { } edited ? DateTime.SpecifyKind(edited, DateTimeKind.Utc) : null,
        view.Deleted,
        view.CanEdit,
        view.CanDelete);
}

public sealed record CommentThreadResponse(CommentResponse First, IReadOnlyList<CommentResponse> Replies, bool Resolved, DateTime? ResolvedUtc, CommentPersonResponse? ResolvedBy);

public sealed record CommentListResponse(IReadOnlyList<CommentThreadResponse> Threads, int OpenCount, int ResolvedCount, bool CanComment)
{
    public static CommentListResponse From(CommentList list) => new(
        [.. list.Threads.Select(t => new CommentThreadResponse(
            CommentResponse.From(t.First),
            [.. t.Replies.Select(CommentResponse.From)],
            t.ResolvedUtc is not null,
            t.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null,
            t.ResolvedBy is { } by ? CommentPersonResponse.From(by) : null))],
        list.OpenCount,
        list.ResolvedCount,
        list.CanComment);
}

/// <param name="NotNotified">COL-02: people the comment mentions who cannot see the guide; a mention never gives access.</param>
public sealed record CommentSavedResponse(CommentResponse Comment, IReadOnlyList<CommentPersonResponse> NotNotified)
{
    public static CommentSavedResponse From(CommentResult result) => new(
        CommentResponse.From(result.Comment!),
        [.. (result.CannotSee ?? []).Select(CommentPersonResponse.From)]);
}

public sealed record MentionCandidateResponse(Guid UserId, string DisplayName, string Email, bool CanSee);
