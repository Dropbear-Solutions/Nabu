using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Web.Accounts;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// LIB-08 (ADR 0031, ADR 0084): the trash of the current workspace, as on the Trash page. The caller sees, restores and
/// deletes forever the entries they could manage if they were not deleted (Owners and Admins: every one). An entry they
/// may not manage, or of another workspace, answers 404 as one that does not exist; so does the trash for Guests (USR-07).
/// With a token, entries of pages need the page scopes too: without <c>pages:read</c> none are listed, and without
/// <c>pages:write</c> none is restored or deleted (SEC-08).
/// </summary>
public static class TrashEndpoints
{
    public static RouteGroupBuilder MapTrashEndpoints(this RouteGroupBuilder api)
    {
        var trash = api.MapGroup("/trash").WithTags("Trash").RequireAuthorization(Policies.LibraryReader);
        trash.MapGet("/", ListAsync)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListTrash")
            .WithSummary("Lists the trash entries the caller may restore, newest deletion first, 50 at a time: cursor is the nextCursor of the answer before; nextCursor is null on the last page. Each entry is a guide, a page or a folder (with everything deleted with it), with where it was when the caller may see that folder, and when it leaves the trash for good. Entries of pages need pages:read as well. Guests get 404 (USR-07).");
        trash.MapPost("/{entryId:guid}/restore", RestoreAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("RestoreTrashEntry")
            .WithSummary("Restores everything deleted with the entry (the trashEntryId a deletion answers with). It goes back where it was; if that folder is in the trash or gone, into the caller's personal space (movedToPersonalSpace). Manage on the item is needed; a page's entry needs pages:write as well.");
        trash.MapDelete("/{entryId:guid}", DeleteAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("DeleteTrashEntry")
            .WithSummary("Deletes everything in the entry forever, now instead of when the workspace's retention ends. Manage on the item is needed; a page's entry needs pages:write as well. 409 when a folder still holds items deleted earlier on their own: delete those first.");
        return api;
    }

    /// <summary>
    /// RFC 7240: the client asked for the deleted item's trash entry in the answer (<c>Prefer: return=representation</c>).
    /// Deleting a guide answers 204 without it otherwise, as version 1 always has (ADR 0084).
    /// </summary>
    internal static bool PrefersRepresentation(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var wanted = context.Request.Headers["Prefer"]
            .SelectMany(v => (v ?? string.Empty).Split(','))
            .Any(p => string.Equals(p.Split(';')[0].Trim(), "return=representation", StringComparison.OrdinalIgnoreCase));
        if (wanted)
        {
            context.Response.Headers["Preference-Applied"] = "return=representation";
        }

        return wanted;
    }

    private static async Task<Results<Ok<TrashListResponse>, ValidationProblem, ForbidHttpResult>> ListAsync(
        string? cursor,
        HttpContext context,
        CurrentWorkspace current,
        TrashService trash,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (!string.IsNullOrEmpty(cursor) && !TrashService.IsCursor(cursor))
        {
            var error = l["Use the nextCursor of an earlier answer, or leave cursor out."].Value;
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["cursor"] = [error] }, title: error);
        }

        var list = await trash.ListAsync(session.WorkspaceId, session.UserId, session.Role, cursor, includePages: context.User.HasApiScope(ApiScopes.PagesRead), cancellationToken);
        return TypedResults.Ok(new TrashListResponse([.. list.Items.Select(TrashEntryResponse.From)], list.Next, list.RetentionDays));
    }

    private static async Task<Results<Ok<TrashRestoredResponse>, NotFound, ProblemHttpResult, ForbidHttpResult>> RestoreAsync(
        Guid entryId,
        HttpContext context,
        CurrentWorkspace current,
        TrashService trash,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (await PageScopeRefusalAsync(context, session, entryId, trash, l, cancellationToken) is { } refused)
        {
            return refused;
        }

        var result = await trash.RestoreAsync(session.UserId, entryId, session.WorkspaceId, cancellationToken);
        return result is { Outcome: LibraryOutcome.Done, Item: { } item }
            ? TypedResults.Ok(new TrashRestoredResponse(item.Type, item.Id, result.Name, result.FolderId, result.MovedToPersonalSpace))
            : TypedResults.NotFound();
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult, ForbidHttpResult>> DeleteAsync(
        Guid entryId,
        HttpContext context,
        CurrentWorkspace current,
        TrashService trash,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (await PageScopeRefusalAsync(context, session, entryId, trash, l, cancellationToken) is { } refused)
        {
            return refused;
        }

        var result = await trash.DeleteForeverAsync(session.UserId, entryId, session.WorkspaceId, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.NoContent(),
            LibraryOutcome.Refused => TypedResults.Problem(title: result.Error, statusCode: StatusCodes.Status409Conflict),
            _ => TypedResults.NotFound(),
        };
    }

    /// <summary>
    /// SEC-08 (ADR 0084): 403 for a token without <c>pages:write</c> on an entry of a page the caller may manage. Any
    /// other entry goes on, and one they may not manage answers 404 from the command, as without a token.
    /// </summary>
    private static async Task<ProblemHttpResult?> PageScopeRefusalAsync(
        HttpContext context,
        WorkspaceSession session,
        Guid entryId,
        TrashService trash,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken) =>
        !context.User.HasApiScope(ApiScopes.PagesWrite)
        && await trash.EntryTypeAsync(session.UserId, entryId, session.WorkspaceId, cancellationToken) == ItemType.Page
            ? ApiScopeEndpointExtensions.InsufficientScope(context, ApiScopes.PagesWrite, l)
            : null;
}

/// <summary>A page of the trash; <see cref="NextCursor"/> asks for the next one (<c>cursor</c>), null on the last.</summary>
internal sealed record TrashListResponse(IReadOnlyList<TrashEntryResponse> Items, string? NextCursor, int RetentionDays);

/// <summary>One trash entry. <see cref="Location"/> is null when the caller may not see the folder the item was in.</summary>
internal sealed record TrashEntryResponse(
    Guid Id,
    ItemType ItemType,
    Guid ItemId,
    string Name,
    DateTime DeletedUtc,
    DateTime PurgeUtc,
    string? DeletedBy,
    TrashLocationResponse? Location)
{
    public static TrashEntryResponse From(TrashItem item) => new(
        item.EntryId,
        item.ItemType,
        item.ItemId,
        item.Name,
        item.DeletedUtc,
        item.PurgeUtc,
        item.DeletedBy,
        item.Location is { } at ? new TrashLocationResponse(at.FolderId, at.Name, at.IsPersonal, at.PersonalSpaceOf, at.InTrash) : null);
}

/// <summary>
/// Where an item was: <see cref="FolderId"/> null for the top level; <see cref="PersonalSpaceOf"/>, someone else's
/// personal space; <see cref="InTrash"/>, a folder in the trash itself, so a restore puts the item in the caller's.
/// </summary>
internal sealed record TrashLocationResponse(Guid? FolderId, string? Name, bool IsPersonal, string? PersonalSpaceOf, bool InTrash);

/// <summary>What a restore brought back and the folder it is now in (null for a folder back at the top level).</summary>
internal sealed record TrashRestoredResponse(ItemType ItemType, Guid ItemId, string Name, Guid? FolderId, bool MovedToPersonalSpace);
