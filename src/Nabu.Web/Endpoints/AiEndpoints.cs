using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Core.Ai;
using Nabu.Infrastructure.Ai;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Guides;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// AI-02 to AI-05 (ADR 0062): suggestions for a guide, for the people who can edit it (404 for a guide the caller
/// cannot see, 403 for a viewer, SEC-15). While AI is off for the server or the guide's workspace, every one of these
/// answers 404 and nothing is sent anywhere. A suggestion changes nothing until it is accepted.
/// </summary>
internal static class AiEndpoints
{
    public static RouteGroupBuilder MapAiEndpoints(this RouteGroupBuilder api)
    {
        var ai = api.MapGroup("/guides/{guideId:guid}/ai/suggestions").WithTags("AI")
            .RequireAuthorization(Policies.GuideEdit)
            .AddEndpointFilter(OnlyWhileOnAsync);
        ai.MapGet("/", ListAsync)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListAiSuggestions")
            .WithSummary("The guide's AI suggestions nobody has accepted or rejected yet, each with the change word by word. A stale one (what it would change was edited since) can only be rejected.");
        ai.MapPost("/", SuggestAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .RequireRateLimiting(RateLimits.Ai)
            .WithName("RequestAiSuggestions")
            .WithSummary("Asks the AI for suggestions: StepText (better instructions), Overview (title, description and summary), Tips (tips, warnings and prerequisites) or ControlLabels (names for controls of steps marked \"label unknown\", read from their screenshots). Earlier undecided suggestions of the same kind are replaced. Counts against the workspace's monthly AI allowance.");
        ai.MapPost("/{suggestionId:guid}/accept", AcceptAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("AcceptAiSuggestion")
            .WithSummary("Applies a suggestion as an edit by the caller. The first accepted from a request keeps the guide as it was as a version first. 409 if it was decided already or what it would change was edited since.");
        ai.MapPost("/{suggestionId:guid}/reject", RejectAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("RejectAiSuggestion")
            .WithSummary("Turns a suggestion down; the guide does not change.");
        ai.MapPost("/reject-all", RejectAllAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("RejectAllAiSuggestions")
            .WithSummary("Turns down every suggestion of the guide nobody has decided on.");

        // AI-06: a draft page made from guides. Pages are written as guides are (the guides scopes, as PageEndpoints).
        api.MapPost("/ai/documents", CreateDocumentAsync).WithTags("AI")
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .RequireRateLimiting(RateLimits.Ai)
            .WithName("CreateAiDocument")
            .WithSummary("Makes a draft page from up to 10 guides the caller can read, following a page template's outline (sop, onboarding, training, runbook, ticket-response or blank) and an instruction. The page is the caller's, in their own space unless folderId is given, and ends with the guides as live blocks under \"Sources\". Counts against the workspace's monthly AI allowance; 404 while AI is off.");
        return api;
    }

    /// <summary>
    /// AI-06: the draft page made, as 201 with where it is; 404 while AI is off for the server or the workspace, as for
    /// the other AI routes; 409 without a provider or allowance; 502 when the provider fails or its answer is unusable.
    /// </summary>
    private static async Task<Results<Created<AiDocumentResponse>, ValidationProblem, NotFound, ForbidHttpResult, Conflict<ProblemDetails>, ProblemHttpResult>> CreateDocumentAsync(
        AiDocumentRequestBody request,
        CurrentWorkspace current,
        AiSettingsService settings,
        AiDocumentService documents,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var status = await settings.StatusAsync(session.WorkspaceId, cancellationToken);
        if (status.Off is AiOffReason.ServerOff or AiOffReason.WorkspaceOff)
        {
            return TypedResults.NotFound();
        }

        var result = await documents.CreateAsync(
            session.WorkspaceId,
            session.UserId,
            session.Role,
            new AiDocumentRequest(request.GuideIds ?? [], request.Template, request.Instruction, request.FolderId),
            cancellationToken);
        if (result.PageId is { } pageId)
        {
            return TypedResults.Created($"/api/v1/pages/{pageId}", new AiDocumentResponse(pageId, $"/pages/{pageId}/edit"));
        }

        return result.Status switch
        {
            null => Invalid(result.Error!),
            { Available: false } => TypedResults.Conflict(new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = result.Error }),
            _ => TypedResults.Problem(statusCode: StatusCodes.Status502BadGateway, title: result.Error),
        };
    }

    /// <summary>AI off for the server or the workspace: the endpoints do not exist.</summary>
    private static async ValueTask<object?> OnlyWhileOnAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var settings = http.RequestServices.GetRequiredService<AiSettingsService>();
        var status = await settings.StatusAsync(http.GetGuideAccess().Guide.WorkspaceId, http.RequestAborted);
        return status.Off is AiOffReason.ServerOff or AiOffReason.WorkspaceOff ? TypedResults.NotFound() : await next(context);
    }

    private static async Task<Ok<AiSuggestionListResponse>> ListAsync(HttpContext context, AiSuggestionService suggestions, AiSettingsService settings, CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var pending = await suggestions.PendingAsync(access.Guide, cancellationToken);
        var status = await settings.StatusAsync(access.Guide.WorkspaceId, cancellationToken);
        return TypedResults.Ok(new AiSuggestionListResponse([.. pending.Select(ToResponse)], ToResponse(status), null));
    }

    private static async Task<Results<Ok<AiSuggestionListResponse>, ValidationProblem, Conflict<ProblemDetails>, ProblemHttpResult>> SuggestAsync(
        AiSuggestRequest request,
        HttpContext context,
        AiSuggestionService suggestions,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (request.Kind is not { } kind || !Enum.IsDefined(kind))
        {
            return Invalid(l["Choose what to suggest: StepText, Overview, Tips or ControlLabels."], "kind");
        }

        if (request.StepIds is { Count: > AiSuggestionService.MaxSteps })
        {
            return Invalid(l["Choose at most {0} steps.", AiSuggestionService.MaxSteps], "stepIds");
        }

        var access = context.GetGuideAccess();
        var result = await suggestions.SuggestAsync(access, kind, request.StepIds, cancellationToken);
        if (result.Succeeded)
        {
            return TypedResults.Ok(new AiSuggestionListResponse([.. result.Suggestions.Select(ToResponse)], result.Status is null ? null : ToResponse(result.Status), result.Note));
        }

        return result.Status switch
        {
            // Nothing to ask about, such as a guide without steps.
            null => Invalid(result.Error!),

            // No provider, or the month's allowance is used up (AI-07).
            { Available: false } => TypedResults.Conflict(new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = result.Error }),

            // The provider failed, or its answer could not be used.
            _ => TypedResults.Problem(statusCode: StatusCodes.Status502BadGateway, title: result.Error),
        };
    }

    private static async Task<Results<Ok<AiDecisionResponse>, NotFound, Conflict<ProblemDetails>, ValidationProblem>> AcceptAsync(
        Guid suggestionId,
        HttpContext context,
        AiSuggestionService suggestions,
        CancellationToken cancellationToken) =>
        Decision(await suggestions.AcceptAsync(context.GetGuideAccess(), suggestionId, cancellationToken));

    private static async Task<Results<Ok<AiDecisionResponse>, NotFound, Conflict<ProblemDetails>, ValidationProblem>> RejectAsync(
        Guid suggestionId,
        HttpContext context,
        AiSuggestionService suggestions,
        CancellationToken cancellationToken) =>
        Decision(await suggestions.RejectAsync(context.GetGuideAccess(), suggestionId, cancellationToken));

    private static async Task<Ok<AiRejectAllResponse>> RejectAllAsync(HttpContext context, AiSuggestionService suggestions, CancellationToken cancellationToken) =>
        TypedResults.Ok(new AiRejectAllResponse(await suggestions.RejectAllAsync(context.GetGuideAccess(), cancellationToken)));

    private static Results<Ok<AiDecisionResponse>, NotFound, Conflict<ProblemDetails>, ValidationProblem> Decision(AiDecisionResult result) => result.Outcome switch
    {
        AiDecisionOutcome.Done => TypedResults.Ok(new AiDecisionResponse(result.VersionNumber)),
        AiDecisionOutcome.NotFound => TypedResults.NotFound(),
        AiDecisionOutcome.Conflict => TypedResults.Conflict(new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = result.Error }),
        _ => Invalid(result.Error!),
    };

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);

    internal static AiStatusResponse ToResponse(AiStatus status) =>
        new(status.Available, status.Off, status.TokensUsed, status.TokenLimit, status.ResetsUtc);

    private static AiSuggestionResponse ToResponse(AiSuggestionView s) =>
        new(s.Id, s.BatchId, s.Kind, s.StepId, s.StepNumber, s.Before, s.After, s.Diff, s.Stale, s.CreatedUtc);
}

internal sealed record AiSuggestRequest(AiSuggestionRequest? Kind, IReadOnlyList<Guid>? StepIds);

/// <summary>AI-06: the guides (at most 10, in order), a page template's key, an instruction, and where the page goes.</summary>
internal sealed record AiDocumentRequestBody(IReadOnlyList<Guid>? GuideIds, string? Template, string? Instruction, Guid? FolderId);

/// <summary>AI-06: the draft page made, and where to edit it.</summary>
internal sealed record AiDocumentResponse(Guid PageId, string EditUrl);

internal sealed record AiStatusResponse(bool Available, AiOffReason Off, long TokensUsed, long TokenLimit, DateTime ResetsUtc);

internal sealed record AiSuggestionResponse(
    Guid Id,
    Guid BatchId,
    AiSuggestionKind Kind,
    Guid? StepId,
    int? StepNumber,
    string? Before,
    string After,
    IReadOnlyList<DiffSpan> Diff,
    bool Stale,
    DateTime CreatedUtc);

internal sealed record AiSuggestionListResponse(IReadOnlyList<AiSuggestionResponse> Suggestions, AiStatusResponse? Status, string? Note);

internal sealed record AiDecisionResponse(int? VersionNumber);

internal sealed record AiRejectAllResponse(int Rejected);
