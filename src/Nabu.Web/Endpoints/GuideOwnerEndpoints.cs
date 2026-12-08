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
/// COL-05 (ADR 0041): giving a guide to someone else. The guide policy lets in everyone who manages the guide (a guide
/// they cannot see answers 404, SEC-15); the service then allows only its owner and the workspace's owners and admins
/// (403 for anyone else). Ownership decides who manages the guide, so a token needs the <c>sharing</c> scope.
/// </summary>
internal static class GuideOwnerEndpoints
{
    public static RouteGroupBuilder MapGuideOwnerEndpoints(this RouteGroupBuilder api)
    {
        var owner = api.MapGroup("/guides/{guideId:guid}/owner").WithTags("Guides").RequireAuthorization(Policies.GuideManage).RequireApiScope(ApiScopes.Sharing);
        owner.MapPost("", TransferAsync)
            .WithName("TransferGuideOwnership")
            .WithSummary("Makes another person the owner of the guide: an active editor, admin or owner of its workspace. Only the guide's owner and workspace owners and admins can. A guide in the previous owner's personal space moves to the new owner's; the previous owner keeps Edit unless they are an owner or admin.");
        owner.MapGet("/candidates", CandidatesAsync)
            .WithName("ListGuideOwnerCandidates")
            .WithSummary("People the guide could be given to whose name or email contains q, at most 10.");
        return api;
    }

    private static async Task<Results<Ok<GuideOwnerResponse>, NotFound, ProblemHttpResult, ValidationProblem>> TransferAsync(
        TransferOwnershipRequest? request,
        HttpContext context,
        GuideOwnershipService ownership,
        CancellationToken cancellationToken)
    {
        var result = await ownership.TransferAsync(context.GetGuideAccess(), request?.UserId ?? Guid.Empty, cancellationToken);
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
        GuideOwnershipService ownership,
        CancellationToken cancellationToken)
    {
        var (result, candidates) = await ownership.CandidatesAsync(context.GetGuideAccess(), q, cancellationToken);
        return result.Outcome == LibraryOutcome.Done
            ? TypedResults.Ok<IReadOnlyList<OwnerCandidateResponse>>([.. candidates.Select(c => new OwnerCandidateResponse(c.UserId, c.DisplayName, c.Email, c.Role))])
            : TypedResults.Problem(title: result.Error, statusCode: StatusCodes.Status403Forbidden);
    }
}

internal sealed record TransferOwnershipRequest(Guid? UserId);

/// <summary>
/// The guide's owner after a transfer, the folder it is in, whether it moved there from the previous owner's personal
/// space, and the access the previous owner keeps through a grant (null for owners and admins, who manage everything).
/// </summary>
internal sealed record GuideOwnerResponse(PersonResponse Owner, Guid FolderId, bool Moved, AccessLevel? PreviousOwnerLevel);

internal sealed record OwnerCandidateResponse(Guid UserId, string DisplayName, string? Email, WorkspaceRole Role);
