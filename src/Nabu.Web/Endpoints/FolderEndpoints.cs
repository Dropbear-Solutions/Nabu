using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// LIB-03: the folder tree of the current workspace and its commands. Each command checks the caller's level on the
/// folder; a folder they cannot see answers 404, like one that does not exist (FolderIdorTests).
/// </summary>
public static class FolderEndpoints
{
    public static RouteGroupBuilder MapFolderEndpoints(this RouteGroupBuilder api)
    {
        var folders = api.MapGroup("/folders").WithTags("Folders");
        folders.MapGet("/", TreeAsync)
            .RequireAuthorization(Policies.LibraryReader)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListFolders")
            .WithSummary("Lists the folders of the current workspace that the caller can see, with what they may do with each. A folder whose parent they cannot see has no parent. Guests get 404 (USR-07).");
        folders.MapPost("/", CreateAsync)
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("CreateFolder")
            .WithSummary("Makes a folder at the top level or in parentId.");
        folders.MapPatch("/{folderId:guid}", UpdateAsync)
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("UpdateFolder")
            .WithSummary("Renames a folder (Edit) or makes it Restricted or open (Manage). With a token, making it Restricted or open also needs the sharing scope.");
        folders.MapPut("/{folderId:guid}/parent", MoveAsync)
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("MoveFolder")
            .WithSummary("Moves a folder with everything in it into parentId, or to the top level when parentId is null (Manage).");
        folders.MapPut("/{folderId:guid}/approvals", SetApprovalsAsync)
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("SetFolderApprovals")
            .WithSummary("Sets how many approvals a change to a guide in the folder or below needs before its readers get it (0 to 10; 0 for none; Manage). A folder below cannot require fewer than one above. With a token, this also needs the sharing scope (COL-04).");
        folders.MapDelete("/{folderId:guid}", DeleteAsync)
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("DeleteFolder")
            .WithSummary("Moves a folder with everything in it to the trash (Manage). Answers with the trash entry (trashEntryId), which POST /api/v1/trash/{entryId}/restore restores.");
        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<FolderResponse>>, ForbidHttpResult>> TreeAsync(CurrentWorkspace current, FolderCommands folders, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var tree = await folders.TreeAsync(session.WorkspaceId, session.UserId, session.Role, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<FolderResponse>>([.. tree.Select(f => FolderResponse.From(f, session.UserId))]);
    }

    private static async Task<Results<Created<FolderCreatedResponse>, NotFound, ValidationProblem, ForbidHttpResult>> CreateAsync(
        CreateFolderRequest request,
        CurrentWorkspace current,
        FolderCommands folders,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var result = await folders.CreateAsync(session.WorkspaceId, session.UserId, session.Role, request.ParentId, request.Name, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.Created($"/api/v1/folders/{result.FolderId}", new FolderCreatedResponse(result.FolderId!.Value)),
            LibraryOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!),
        };
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult, ProblemHttpResult>> UpdateAsync(
        Guid folderId,
        UpdateFolderRequest request,
        HttpContext context,
        CurrentWorkspace current,
        FolderCommands folders,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        // SEC-08 (ADR 0037): a Restricted folder changes who can open what is in it, so a token also needs "sharing".
        if (request.Restricted is not null && ApiScopeEndpointExtensions.InsufficientScope(context, ApiScopes.Sharing, l) is { } refused)
        {
            return refused;
        }

        if (request.Name is not null)
        {
            var renamed = await folders.RenameAsync(session.UserId, folderId, request.Name, cancellationToken);
            if (renamed.Outcome != LibraryOutcome.Done)
            {
                return renamed.Outcome == LibraryOutcome.NotFound ? TypedResults.NotFound() : Invalid(renamed.Error!, "name");
            }
        }

        if (request.Restricted is { } restricted)
        {
            var changed = await folders.SetRestrictedAsync(session.UserId, folderId, restricted, cancellationToken);
            if (changed.Outcome != LibraryOutcome.Done)
            {
                return changed.Outcome == LibraryOutcome.NotFound ? TypedResults.NotFound() : Invalid(changed.Error!, "restricted");
            }
        }

        return TypedResults.NoContent();
    }

    /// <summary>COL-04 (ADR 0058): what a folder requires before readers get a change.</summary>
    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult, ProblemHttpResult>> SetApprovalsAsync(
        Guid folderId,
        SetFolderApprovalsRequest request,
        HttpContext context,
        CurrentWorkspace current,
        FolderCommands folders,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        // Like a Restricted folder, this changes what people can read, so a token also needs "sharing".
        if (ApiScopeEndpointExtensions.InsufficientScope(context, ApiScopes.Sharing, l) is { } refused)
        {
            return refused;
        }

        if (request.RequiredApprovals is not { } required)
        {
            return Invalid(l["Choose from 0 to {0} approvals.", Nabu.Infrastructure.Guides.ApprovalPolicy.MaxRequired], "requiredApprovals");
        }

        var result = await folders.SetRequiredApprovalsAsync(session.UserId, folderId, required, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.NoContent(),
            LibraryOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!, "requiredApprovals"),
        };
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> MoveAsync(
        Guid folderId,
        MoveFolderRequest request,
        CurrentWorkspace current,
        FolderCommands folders,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var result = await folders.MoveAsync(session.UserId, folderId, request.ParentId, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.NoContent(),
            LibraryOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!, "parentId"),
        };
    }

    private static async Task<Results<Ok<TrashedResponse>, NotFound, ValidationProblem, ForbidHttpResult>> DeleteAsync(
        Guid folderId,
        CurrentWorkspace current,
        TrashService trash,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var result = await trash.DeleteFolderAsync(session.UserId, folderId, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.Ok(new TrashedResponse(result.EntryId!.Value)),
            LibraryOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!),
        };
    }

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

/// <summary>A folder of the tree. <c>Mine</c> marks the caller's own personal space.</summary>
internal sealed record FolderResponse(
    Guid Id,
    Guid? ParentId,
    string Name,
    FolderKind Kind,
    bool Restricted,
    bool Mine,
    string? OwnerName,
    AccessLevel Permission,
    bool CanCreate,
    int RequiredApprovals = 0)
{
    /// <summary>COL-04: <c>requiredApprovals</c> is the folder's own setting (a folder above may require more).</summary>
    public static FolderResponse From(FolderView folder, Guid userId) =>
        new(folder.Id, folder.ParentId, folder.Name, folder.Kind, folder.IsRestricted, folder.Kind == FolderKind.Personal && folder.OwnerUserId == userId, folder.OwnerName, folder.Level, folder.CanCreateIn, folder.RequiredApprovals);
}

/// <summary>COL-04: how many approvals the folder requires; 0 for none.</summary>
internal sealed record SetFolderApprovalsRequest(int? RequiredApprovals);

internal sealed record FolderCreatedResponse(Guid Id);

internal sealed record TrashedResponse(Guid TrashEntryId);

internal sealed record CreateFolderRequest(Guid? ParentId, string? Name);

internal sealed record UpdateFolderRequest(string? Name, bool? Restricted);

internal sealed record MoveFolderRequest(Guid? ParentId);

internal sealed record MoveGuideRequest(Guid FolderId);
