using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>LIB-04 tags and LIB-07 favourites.</summary>
public static class TagEndpoints
{
    public static RouteGroupBuilder MapTagEndpoints(this RouteGroupBuilder api)
    {
        var tags = api.MapGroup("/tags").WithTags("Tags");
        tags.MapGet("/", ListAsync)
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListTags")
            .WithSummary("Lists the tags of the current workspace, by name.");
        tags.MapPatch("/{tagId:guid}", RenameAsync)
            .RequireAuthorization(Policies.WorkspaceAdmin)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("UpdateTag")
            .WithSummary("Admins rename a tag (every guide keeps it) or give it a colour: grey, blue, indigo, purple, pink, red, orange, yellow, green, teal or cyan.");
        tags.MapDelete("/{tagId:guid}", DeleteAsync)
            .RequireAuthorization(Policies.WorkspaceAdmin)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("DeleteTag")
            .WithSummary("Admins delete a tag; it comes off every guide.");

        var guides = api.MapGroup("/guides").WithTags("Guides").RequireApiScope(ApiScopes.GuidesWrite);
        guides.MapPut("/{guideId:guid}/tags", SetGuideTagsAsync)
            .RequireAuthorization(Policies.GuideEdit)
            .WithName("SetGuideTags")
            .WithSummary("Gives the guide exactly these tags. Names that are not tags yet become tags (Editors and above).");
        guides.MapPut("/{guideId:guid}/favourite", (HttpContext context, FavouriteService favourites, CancellationToken cancellationToken) => SetFavouriteAsync(context, favourites, true, cancellationToken))
            .RequireAuthorization(Policies.GuideView)
            .WithName("AddFavourite")
            .WithSummary("Marks the guide as one of the caller's favourites.");
        guides.MapDelete("/{guideId:guid}/favourite", (HttpContext context, FavouriteService favourites, CancellationToken cancellationToken) => SetFavouriteAsync(context, favourites, false, cancellationToken))
            .RequireAuthorization(Policies.GuideView)
            .WithName("RemoveFavourite")
            .WithSummary("Takes the guide off the caller's favourites.");
        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<TagResponse>>, ForbidHttpResult>> ListAsync(
        CurrentWorkspace current,
        TagService tags,
        IPermissionService permissions,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        // USR-07: a Guest sees only the tags on guides shared with them.
        var visible = permissions.VisibleGuides(session.WorkspaceId, session.UserId, session.Role);
        return TypedResults.Ok<IReadOnlyList<TagResponse>>([.. (await tags.ListForAsync(session.WorkspaceId, session.Role, visible, cancellationToken)).Select(TagResponse.From)]);
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> RenameAsync(
        Guid tagId,
        RenameTagRequest request,
        CurrentWorkspace current,
        TagService tags,
        NabuDbContext db,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (!await db.Tags.AnyAsync(t => t.Id == tagId && t.WorkspaceId == session.WorkspaceId, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        if (request.Name is not null)
        {
            var renamed = await tags.RenameAsync(session.WorkspaceId, session.UserId, session.Role, tagId, request.Name, cancellationToken);
            if (!renamed.Succeeded)
            {
                return Invalid(renamed.Error!, "name");
            }
        }

        if (request.Colour is not null)
        {
            var coloured = await tags.SetColourAsync(session.WorkspaceId, session.Role, tagId, request.Colour, cancellationToken);
            if (!coloured.Succeeded)
            {
                return Invalid(coloured.Error!, "colour");
            }
        }

        return TypedResults.NoContent();
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ForbidHttpResult>> DeleteAsync(
        Guid tagId,
        CurrentWorkspace current,
        TagService tags,
        NabuDbContext db,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (!await db.Tags.AnyAsync(t => t.Id == tagId && t.WorkspaceId == session.WorkspaceId, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        var result = await tags.DeleteAsync(session.WorkspaceId, session.UserId, session.Role, tagId, cancellationToken);
        return result.Succeeded ? TypedResults.NoContent() : Invalid(result.Error!);
    }

    private static async Task<Results<Ok<IReadOnlyList<TagResponse>>, ValidationProblem>> SetGuideTagsAsync(
        SetTagsRequest request,
        HttpContext context,
        TagService tags,
        CancellationToken cancellationToken)
    {
        var result = await tags.SetGuideTagsAsync(context.GetGuideAccess(), request.Tags ?? [], cancellationToken);
        return result.Succeeded
            ? TypedResults.Ok<IReadOnlyList<TagResponse>>([.. result.Value!.Select(TagResponse.From)])
            : Invalid(result.Error!, "tags");
    }

    private static async Task<NoContent> SetFavouriteAsync(HttpContext context, FavouriteService favourites, bool favourite, CancellationToken cancellationToken)
    {
        await favourites.SetAsync(context.GetGuideAccess(), favourite, cancellationToken);
        return TypedResults.NoContent();
    }

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

internal sealed record TagResponse(Guid Id, string Name, string Colour)
{
    public static TagResponse From(TagView tag) => new(tag.Id, tag.Name, tag.Colour ?? "grey");
}

internal sealed record RenameTagRequest(string? Name, string? Colour = null);

internal sealed record SetTagsRequest(IReadOnlyList<string>? Tags);
