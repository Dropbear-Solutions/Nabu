using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// COL-05 (ADR 0041): giving a guide, or (ADR 0074) a page, to someone else. The item's policy lets in everyone who
/// manages it (an item they cannot see answers 404, SEC-15); the service then allows only its owner and the
/// workspace's owners and admins (403 for anyone else). Ownership decides who manages the item, so a token needs the
/// <c>sharing</c> scope.
/// </summary>
internal static class OwnerEndpoints
{
    public static RouteGroupBuilder MapOwnerEndpoints(this RouteGroupBuilder api)
    {
        Map(api.MapGroup("/guides/{guideId:guid}/owner").WithTags("Guides").RequireAuthorization(Policies.GuideManage), "Guide", "guide");
        Map(api.MapGroup("/pages/{pageId:guid}/owner").WithTags("Pages").RequireAuthorization(Policies.PageManage), "Page", "page");
        return api;
    }

    private static void Map(RouteGroupBuilder owner, string kind, string noun)
    {
        owner.RequireApiScope(ApiScopes.Sharing);
        owner.MapPost("", TransferAsync)
            .WithName($"Transfer{kind}Ownership")
            .WithSummary($"Makes another person the owner of the {noun}: an active editor, admin or owner of its workspace. Only the {noun}'s owner and workspace owners and admins can. A {noun} in the previous owner's personal space moves to the new owner's; the previous owner keeps Edit unless they are an owner or admin.");
        owner.MapGet("/candidates", CandidatesAsync)
            .WithName($"List{kind}OwnerCandidates")
            .WithSummary($"People the {noun} could be given to whose name or email contains q, at most 10.");
    }

    private static async Task<Results<Ok<GuideOwnerResponse>, NotFound, ProblemHttpResult, ValidationProblem>> TransferAsync(
        TransferOwnershipRequest? request,
        HttpContext context,
        OwnershipService ownership,
        CancellationToken cancellationToken)
    {
        var result = await ownership.TransferAsync(context.GetItemAccess(), request?.UserId ?? Guid.Empty, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.Ok(new GuideOwnerResponse(new PersonResponse(result.OwnerId!.Value, result.OwnerName ?? string.Empty), result.FolderId!.Value, result.Moved, result.PreviousOwnerLevel)),
            LibraryOutcome.NotFound => TypedResults.NotFound(),
            _ when result.Forbidden => TypedResults.Problem(title: result.Error, statusCode: StatusCodes.Status403Forbidden),
            _ => TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["userId"] = [result.Error!] }, title: result.Error),
        };
    }

    private static async Task<Results<Ok<IReadOnlyList<OwnerCandidateResponse>>, ProblemHttpResult>> CandidatesAsync(
        string? q,
        HttpContext context,
        OwnershipService ownership,
        CancellationToken cancellationToken)
    {
        var (result, candidates) = await ownership.CandidatesAsync(context.GetItemAccess(), q, cancellationToken);
        return result.Outcome == LibraryOutcome.Done
            ? TypedResults.Ok<IReadOnlyList<OwnerCandidateResponse>>([.. candidates.Select(c => new OwnerCandidateResponse(c.UserId, c.DisplayName, c.Email, c.Role))])
            : TypedResults.Problem(title: result.Error, statusCode: StatusCodes.Status403Forbidden);
    }
}

internal sealed record TransferOwnershipRequest(Guid? UserId);

/// <summary>
/// The item's owner after a transfer, the folder it is in, whether it moved there from the previous owner's personal
/// space, and the access the previous owner keeps through a grant (null for owners and admins, who manage everything).
/// </summary>
internal sealed record GuideOwnerResponse(PersonResponse Owner, Guid FolderId, bool Moved, AccessLevel? PreviousOwnerLevel);

internal sealed record OwnerCandidateResponse(Guid UserId, string DisplayName, string? Email, WorkspaceRole Role);
