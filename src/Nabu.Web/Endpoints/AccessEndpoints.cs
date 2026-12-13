using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Accounts;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// USR-05 and USR-06: who can open a folder, a guide or a page (ADR 0074), and at which level (View, Comment, Edit or Manage), for
/// people and teams. Only people who manage the item use these routes: a guide or folder the caller cannot see answers
/// 404 (SEC-15, the IDOR suites), one they can see but not manage 403. The older <c>/shares</c> routes of a guide
/// (SHR-01) keep working for people only, with View or Edit.
/// </summary>
internal static class AccessEndpoints
{
    public static RouteGroupBuilder MapAccessEndpoints(this RouteGroupBuilder api)
    {
        var guide = api.MapGroup("/guides/{guideId:guid}/access").WithTags("Access").RequireAuthorization(Policies.GuideManage).RequireApiScope(ApiScopes.Sharing);
        Map(guide, "Guide", context => ItemRef.Guide(RouteId(context, "guideId")));
        var page = api.MapGroup("/pages/{pageId:guid}/access").WithTags("Access").RequireAuthorization(Policies.PageManage).RequireApiScope(ApiScopes.Sharing);
        Map(page, "Page", context => ItemRef.Page(RouteId(context, "pageId")));
        var folder = api.MapGroup("/folders/{folderId:guid}/access").WithTags("Access").RequireAuthorization(Policies.WorkspaceMember).RequireApiScope(ApiScopes.Sharing);
        Map(folder, "Folder", context => ItemRef.Folder(RouteId(context, "folderId")));
        api.MapGet("/access-candidates", WorkspaceCandidatesAsync)
            .WithTags("Access")
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.Sharing)
            .WithName("ListWorkspaceAccessCandidates")
            .WithSummary("LIB-09: teams and people of the workspace whose name (or email) contains q, for giving or removing access on many guides, pages and folders at once (bulk actions GiveAccess and RemoveAccess), at most 10 of each. Guests and API keys are included; owners and admins are not.");
        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<AccessCandidateResponse>>, ForbidHttpResult>> WorkspaceCandidatesAsync(
        string? q,
        CurrentWorkspace current,
        GrantService grants,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var candidates = await grants.WorkspaceCandidatesAsync(session.WorkspaceId, session.UserId, session.Role, q, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<AccessCandidateResponse>>(
            [.. candidates.Select(c => new AccessCandidateResponse(c.PrincipalType, c.PrincipalId, c.Name, c.Email, c.Role, c.MaxLevel, c.Members, c.IsApiKey))]);
    }

    /// <summary>The ID in the route (its <c>:guid</c> constraint has already checked it).</summary>
    private static Guid RouteId(HttpContext context, string name) =>
        Guid.Parse(Convert.ToString(context.Request.RouteValues[name], System.Globalization.CultureInfo.InvariantCulture)!, System.Globalization.CultureInfo.InvariantCulture);

    private static void Map(RouteGroupBuilder group, string kind, Func<HttpContext, ItemRef> item)
    {
        group.MapGet("/", (HttpContext context, GrantService grants, CancellationToken ct) => ListAsync(context, item(context), grants, ct))
            .WithName($"List{kind}Access")
            .WithSummary($"Who has access to the {kind.ToLowerInvariant()}: access given on it to people and teams, and access reaching it from the folders above it.");
        group.MapGet("/candidates", (string? q, HttpContext context, GrantService grants, CancellationToken ct) => CandidatesAsync(q, context, item(context), grants, ct))
            .WithName($"List{kind}AccessCandidates")
            .WithSummary($"Teams and people whose name (or email) contains q who could be given access to the {kind.ToLowerInvariant()}, at most 10 of each. Guests are included; owners and admins are not.");
        group.MapPut("/users/{userId:guid}", (Guid userId, SetAccessRequest request, HttpContext context, GrantService grants, CancellationToken ct) =>
                SetAsync(context, item(context), PrincipalType.User, userId, request, grants, ct))
            .WithName($"Set{kind}UserAccess")
            .WithSummary("Gives a member View, Comment, Edit or Manage, or changes their level. Viewers and Guests can be given at most Comment.");
        group.MapDelete("/users/{userId:guid}", (Guid userId, HttpContext context, GrantService grants, CancellationToken ct) =>
                RemoveAsync(context, item(context), PrincipalType.User, userId, grants, ct))
            .WithName($"Remove{kind}UserAccess")
            .WithSummary("Takes away the access given to a member here. Access reaching them from elsewhere stays.");
        group.MapPut("/teams/{teamId:guid}", (Guid teamId, SetAccessRequest request, HttpContext context, GrantService grants, CancellationToken ct) =>
                SetAsync(context, item(context), PrincipalType.Team, teamId, request, grants, ct))
            .WithName($"Set{kind}TeamAccess")
            .WithSummary("Gives a team View, Comment, Edit or Manage, or changes its level. Each member's role still caps what they can do.");
        group.MapDelete("/teams/{teamId:guid}", (Guid teamId, HttpContext context, GrantService grants, CancellationToken ct) =>
                RemoveAsync(context, item(context), PrincipalType.Team, teamId, grants, ct))
            .WithName($"Remove{kind}TeamAccess")
            .WithSummary("Takes away the access given to a team here.");
    }

    private static async Task<Results<Ok<AccessListResponse>, NotFound, ProblemHttpResult>> ListAsync(
        HttpContext context,
        ItemRef item,
        GrantService grants,
        CancellationToken cancellationToken)
    {
        var userId = context.User.GetUserId();
        var result = await grants.ListAsync(userId, item, cancellationToken);
        if (result.Outcome != LibraryOutcome.Done)
        {
            return result.Forbidden ? Forbidden(result) : TypedResults.NotFound();
        }

        var list = result.List!;
        return TypedResults.Ok(new AccessListResponse(
            list.OwnerId is { } owner ? new PersonResponse(owner, list.OwnerName ?? string.Empty) : null,
            [.. list.Entries.Select(AccessEntryResponse.From)],
            [.. list.Inherited.Select(i => new InheritedAccessResponse(i.FolderId, i.FolderName, i.PrincipalType, i.PrincipalId, i.Name, i.Level, i.IsApiKey))]));
    }

    private static async Task<Results<Ok<IReadOnlyList<AccessCandidateResponse>>, NotFound, ProblemHttpResult>> CandidatesAsync(
        string? q,
        HttpContext context,
        ItemRef item,
        GrantService grants,
        CancellationToken cancellationToken)
    {
        var userId = context.User.GetUserId();
        var (result, candidates) = await grants.CandidatesAsync(userId, item, q, cancellationToken);
        if (result.Outcome != LibraryOutcome.Done)
        {
            return result.Forbidden ? Forbidden(result) : TypedResults.NotFound();
        }

        return TypedResults.Ok<IReadOnlyList<AccessCandidateResponse>>(
            [.. candidates.Select(c => new AccessCandidateResponse(c.PrincipalType, c.PrincipalId, c.Name, c.Email, c.Role, c.MaxLevel, c.Members, c.IsApiKey))]);
    }

    private static async Task<Results<Ok<AccessEntryResponse>, NotFound, ProblemHttpResult, ValidationProblem>> SetAsync(
        HttpContext context,
        ItemRef item,
        PrincipalType principalType,
        Guid principalId,
        SetAccessRequest request,
        GrantService grants,
        CancellationToken cancellationToken)
    {
        var userId = context.User.GetUserId();
        // A missing level is checked with the item, so a hidden item still answers 404 whatever the body.
        var result = await grants.SetAsync(userId, item, principalType, principalId, request.Level ?? AccessLevel.None, cancellationToken);
        if (result.Outcome == LibraryOutcome.Done)
        {
            return TypedResults.Ok(AccessEntryResponse.From(result.Entry!));
        }

        if (result.Outcome == LibraryOutcome.NotFound)
        {
            return TypedResults.NotFound();
        }

        return result.Forbidden ? Forbidden(result) : Invalid(result.Error!, "level");
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> RemoveAsync(
        HttpContext context,
        ItemRef item,
        PrincipalType principalType,
        Guid principalId,
        GrantService grants,
        CancellationToken cancellationToken)
    {
        var userId = context.User.GetUserId();
        var result = await grants.RemoveAsync(userId, item, principalType, principalId, cancellationToken);
        if (result.Outcome == LibraryOutcome.Done)
        {
            return TypedResults.NoContent();
        }

        return result.Forbidden ? Forbidden(result) : TypedResults.NotFound();
    }

    /// <summary>403 for an item the caller can see but not manage (one they cannot see answers 404).</summary>
    private static ProblemHttpResult Forbidden(AccessResult result) =>
        TypedResults.Problem(title: result.Error, statusCode: StatusCodes.Status403Forbidden);

    private static ValidationProblem Invalid(string error, string field) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

internal sealed record SetAccessRequest(AccessLevel? Level);

/// <summary>Access given on an item. <c>IsApiKey</c> marks a workspace API key's service account (SEC-08).</summary>
internal sealed record AccessEntryResponse(PrincipalType PrincipalType, Guid PrincipalId, string Name, string? Email, WorkspaceRole? Role, AccessLevel Level, AccessLevel MaxLevel, int? Members, bool IsApiKey)
{
    public static AccessEntryResponse From(AccessEntry entry) =>
        new(entry.PrincipalType, entry.PrincipalId, entry.Name, entry.Email, entry.Role, entry.Level, entry.MaxLevel, entry.Members, entry.IsApiKey);
}

internal sealed record InheritedAccessResponse(Guid FolderId, string? FolderName, PrincipalType PrincipalType, Guid PrincipalId, string Name, AccessLevel Level, bool IsApiKey);

internal sealed record AccessListResponse(PersonResponse? Owner, IReadOnlyList<AccessEntryResponse> Entries, IReadOnlyList<InheritedAccessResponse> Inherited);

internal sealed record AccessCandidateResponse(PrincipalType PrincipalType, Guid PrincipalId, string Name, string? Email, WorkspaceRole? Role, AccessLevel MaxLevel, int? Members, bool IsApiKey);
