using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SHR-01 and SHR-02: the share dialog's API. Every route needs Manage permission on the guide (its owner, workspace
/// owners and admins; SEC-15: 404 for a guide the caller cannot see, 403 for one they can see but not share). ADR
/// 0074: a page's link has the same routes under <c>/pages/{pageId}/link</c>.
/// </summary>
internal static class ShareEndpoints
{
    public static RouteGroupBuilder MapShareEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/workspace/share-links/revoke", RevokeAllLinksAsync)
            .WithTags("Sharing")
            .RequireAuthorization(Policies.WorkspaceAdmin)
            .RequireApiScope(ApiScopes.Sharing)
            .WithName("RevokeAllShareLinks")
            .WithSummary("SHR-11, for incident response: turns off every share link of the workspace's guides and pages at once, or with anyoneOnly only the links anyone can open. Answers how many.");
        api.MapGet("/share-candidates", WorkspaceCandidatesAsync)
            .WithTags("Sharing")
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.Sharing)
            .WithName("ListWorkspaceShareCandidates")
            .WithSummary("LIB-09: members whose name or email contains q that guides can be shared with in bulk, at most 10.");
        var guide = api.MapGroup("/guides/{guideId:guid}").WithTags("Sharing").RequireAuthorization(Policies.GuideManage).RequireApiScope(ApiScopes.Sharing);
        // EXT-02 (ADR 0064): replaced by /access (ADR 0025) in v0.5, kept in version 1 for the clients that call them.
        var replacedOn = new DateOnly(2026, 12, 8);
        guide.MapGet("/shares", ListSharesAsync)
            .Deprecated(replacedOn, "/api/v1/guides/{guideId}/access")
            .WithName("ListShares")
            .WithSummary("The guide's owner and the members it is shared with (SHR-01).");
        guide.MapGet("/shares/candidates", CandidatesAsync)
            .Deprecated(replacedOn, "/api/v1/guides/{guideId}/access/candidates")
            .WithName("ListShareCandidates")
            .WithSummary("Members the guide can still be shared with whose name or email contains q, at most 10.");
        guide.MapPut("/shares/{userId:guid}", ShareAsync)
            .Deprecated(replacedOn, "/api/v1/guides/{guideId}/access/users/{userId}")
            .WithName("ShareGuide")
            .WithSummary("Shares the guide with a member of its workspace with View or Edit permission, or changes it. A Viewer can only be given View.");
        guide.MapDelete("/shares/{userId:guid}", UnshareAsync)
            .Deprecated(replacedOn, "/api/v1/guides/{guideId}/access/users/{userId}")
            .WithName("UnshareGuide")
            .WithSummary("Stops sharing the guide with a member.");
        MapLink(guide, string.Empty, "guide");
        MapLink(api.MapGroup("/pages/{pageId:guid}").WithTags("Sharing").RequireAuthorization(Policies.PageManage).RequireApiScope(ApiScopes.Sharing), "Page", "page");
        return api;
    }

    /// <summary>SHR-02, SHR-04 to SHR-06: an item's link; <paramref name="kind"/> names the page's operations apart.</summary>
    private static void MapLink(RouteGroupBuilder item, string kind, string noun)
    {
        item.MapGet("/link", GetLinkAsync)
            .WithName($"Get{kind}ShareLink")
            .WithSummary($"The {noun}'s share link, if it has one, and the workspace's default link access (SHR-02).");
        item.MapPut("/link", SetLinkAsync)
            .WithName($"Set{kind}ShareLink")
            .WithSummary($"Creates the {noun}'s share link (201) with the given access, or the workspace default; or changes the existing link (200). SHR-04: password sets a password (8 to 128 characters), removePassword removes it. SHR-05: expiresUtc, or expiresOn (the end of that day in the caller's time zone), sets when the link stops working; removeExpiry makes it work until revoked. SHR-06: embedSites lists sites that may show the {noun} through this link, in addition to the workspace's (an empty list removes them). ADM-03: a workspace can ask for a password on links anyone can open and limit how many days links work; a new link without an expiry then gets the longest allowed.");
        item.MapDelete("/link", RevokeLinkAsync)
            .WithName($"Revoke{kind}ShareLink")
            .WithSummary($"Revokes the {noun}'s share link. It stops working at once, images and files included; a new link gets a new address.");
    }

    private static async Task<Ok<GuideSharesResponse>> ListSharesAsync(
        HttpContext context,
        SharingService sharing,
        NabuDbContext db,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var owner = await db.Users.Where(u => u.Id == access.Guide.OwnerId)
            .Select(u => new PersonResponse(u.Id, u.DisplayName))
            .SingleAsync(cancellationToken);
        var people = await sharing.GetSharesAsync(access, cancellationToken);
        return TypedResults.Ok(new GuideSharesResponse(owner, [.. people.Select(ShareResponse.From)]));
    }

    private static async Task<Results<Ok<IReadOnlyList<ShareCandidateResponse>>, ForbidHttpResult>> WorkspaceCandidatesAsync(
        string? q,
        CurrentWorkspace current,
        SharingService sharing,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var candidates = await sharing.FindWorkspaceCandidatesAsync(session.WorkspaceId, session.UserId, session.Role, q, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<ShareCandidateResponse>>(
            [.. candidates.Select(c => new ShareCandidateResponse(c.UserId, c.DisplayName, c.Email, c.Role, c.MaxPermission))]);
    }

    private static async Task<Ok<IReadOnlyList<ShareCandidateResponse>>> CandidatesAsync(
        string? q,
        HttpContext context,
        SharingService sharing,
        CancellationToken cancellationToken)
    {
        var candidates = await sharing.FindCandidatesAsync(context.GetGuideAccess(), q, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<ShareCandidateResponse>>(
            [.. candidates.Select(c => new ShareCandidateResponse(c.UserId, c.DisplayName, c.Email, c.Role, c.MaxPermission))]);
    }

    private static async Task<Results<Ok<ShareResponse>, ValidationProblem>> ShareAsync(
        Guid userId,
        ShareRequest request,
        HttpContext context,
        SharingService sharing,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (request.Permission is not { } permission)
        {
            return Invalid(l["Choose View or Edit."], "permission");
        }

        var result = await sharing.ShareAsync(context.GetGuideAccess(), userId, permission, cancellationToken);
        return result.Succeeded ? TypedResults.Ok(ShareResponse.From(result.Value!)) : Invalid(result.Error!);
    }

    private static async Task<Results<NoContent, ValidationProblem>> UnshareAsync(
        Guid userId,
        HttpContext context,
        SharingService sharing,
        CancellationToken cancellationToken)
    {
        var result = await sharing.UnshareAsync(context.GetGuideAccess(), userId, cancellationToken);
        return result.Succeeded ? TypedResults.NoContent() : Invalid(result.Error!);
    }

    private static async Task<Ok<ShareLinkStateResponse>> GetLinkAsync(
        HttpContext context,
        SharingService sharing,
        NabuDbContext db,
        CancellationToken cancellationToken)
    {
        var access = context.GetItemAccess();
        var link = await sharing.GetLinkAsync(access, cancellationToken);
        var workspace = await db.Workspaces.Where(w => w.Id == access.WorkspaceId)
            .Select(w => new { w.DefaultLinkAccess, w.EmbedOrigins, w.RequirePublicLinkPassword, w.MaxLinkExpiryDays }).SingleAsync(cancellationToken);
        var embedSites = Nabu.Core.Workspaces.EmbedSites.Parse(workspace.EmbedOrigins)?.Count ?? 0;
        return TypedResults.Ok(new ShareLinkStateResponse(
            link is null ? null : ShareLinkResponse.From(link), workspace.DefaultLinkAccess, embedSites, workspace.RequirePublicLinkPassword, workspace.MaxLinkExpiryDays));
    }

    private static async Task<Results<Created<ShareLinkResponse>, Ok<ShareLinkResponse>, ValidationProblem>> SetLinkAsync(
        ShareLinkRequest? request,
        HttpContext context,
        SharingService sharing,
        CancellationToken cancellationToken)
    {
        var access = context.GetItemAccess();
        var expires = request?.ExpiresUtc ?? (request?.ExpiresOn is { } day ? context.User.StartOfUserDayUtc(day.AddDays(1)) : null);
        // ADM-03 and SHR-05 (ADR 0075): the workspace's longest expiry ends with a day in the caller's time zone, as expiresOn does.
        var settings = new LinkSettings(
            request?.Access,
            request?.Password,
            request?.RemovePassword == true,
            expires,
            request?.RemoveExpiry == true,
            (now, days) => context.User.StartOfUserDayUtc(DateOnly.FromDateTime(context.User.ToUserTime(now)).AddDays(days + 1)),
            request?.EmbedSites);
        var result = await sharing.SetLinkAsync(access, settings, cancellationToken);
        if (!result.Succeeded)
        {
            return Invalid(result.Error!);
        }

        var (link, created) = result.Value;
        var response = ShareLinkResponse.From(link);
        var location = access.Item.Type == Core.Permissions.ItemType.Page ? $"/api/v1/pages/{access.Item.Id}/link" : $"/api/v1/guides/{access.Item.Id}/link";
        return created ? TypedResults.Created(location, response) : TypedResults.Ok(response);
    }

    private static async Task<Results<NoContent, ValidationProblem>> RevokeLinkAsync(
        HttpContext context,
        SharingService sharing,
        CancellationToken cancellationToken)
    {
        var result = await sharing.RevokeLinkAsync(context.GetItemAccess(), cancellationToken);
        return result.Succeeded ? TypedResults.NoContent() : Invalid(result.Error!);
    }

    private static async Task<Results<Ok<RevokedLinksResponse>, ValidationProblem, ForbidHttpResult>> RevokeAllLinksAsync(
        RevokeAllLinksRequest? request,
        CurrentWorkspace current,
        SharingService sharing,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var result = await sharing.RevokeAllLinksAsync(session.WorkspaceId, session.UserId, session.Role, request?.AnyoneOnly == true, cancellationToken);
        return result.Succeeded ? TypedResults.Ok(new RevokedLinksResponse(result.Value)) : Invalid(result.Error!);
    }

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

internal sealed record ShareRequest(SharePermission? Permission);

/// <summary>SHR-02, SHR-04 and SHR-05: what to change about the link; a field left out stays as it is.</summary>
/// <remarks>SHR-06 (ADR 0075): <see cref="EmbedSites"/> replaces the link's own sites (an empty list removes them).</remarks>
internal sealed record ShareLinkRequest(LinkAccess? Access, string? Password = null, bool? RemovePassword = null, DateTime? ExpiresUtc = null, DateOnly? ExpiresOn = null, bool? RemoveExpiry = null, IReadOnlyList<string>? EmbedSites = null);

internal sealed record RevokeAllLinksRequest(bool? AnyoneOnly);

internal sealed record RevokedLinksResponse(int Revoked);

internal sealed record GuideSharesResponse(PersonResponse Owner, IReadOnlyList<ShareResponse> People);

internal sealed record ShareResponse(Guid UserId, string DisplayName, string Email, WorkspaceRole Role, SharePermission Permission, SharePermission MaxPermission)
{
    public static ShareResponse From(SharedPerson person) =>
        new(person.UserId, person.DisplayName, person.Email, person.Role, person.Permission, person.MaxPermission);
}

internal sealed record ShareCandidateResponse(Guid UserId, string DisplayName, string Email, WorkspaceRole Role, SharePermission MaxPermission);

/// <summary>
/// <see cref="Url"/> is null when the link can no longer be shown (see <see cref="ShareLinkView"/>): revoke it and
/// create a new one. SHR-04: <see cref="HasPassword"/> says whether it asks for one (never what it is). SHR-05:
/// <see cref="ExpiresUtc"/> is when it stops working, and <see cref="IsExpired"/> whether it has.
/// </summary>
internal sealed record ShareLinkResponse(Guid Id, string? Url, LinkAccess Access, string CreatedBy, DateTime CreatedUtc, bool HasPassword, DateTime? ExpiresUtc, bool IsExpired, string? EmbedUrl, IReadOnlyList<string> EmbedSites)
{
    /// <summary>Times are marked as UTC (they are read back from the database without a zone), so clients do not take them as local time.</summary>
    public static ShareLinkResponse From(ShareLinkView link) =>
        new(
            link.Id,
            link.Url?.ToString(),
            link.Access,
            link.CreatedBy,
            DateTime.SpecifyKind(link.CreatedUtc, DateTimeKind.Utc),
            link.HasPassword,
            link.ExpiresUtc is { } expires ? DateTime.SpecifyKind(expires, DateTimeKind.Utc) : null,
            link.IsExpired,
            link.EmbedUrl?.ToString(),
            link.EmbedSites ?? []);
}

/// <summary>SHR-06: <see cref="EmbedSites"/> is how many sites may show the workspace's guides (the embed code works only there).</summary>
/// <remarks>
/// ADM-03 and SHR-05 (ADR 0075): <see cref="RequirePublicLinkPassword"/> and <see cref="MaxExpiryDays"/> are the
/// workspace's rules for links, which a change to the link must meet.
/// </remarks>
internal sealed record ShareLinkStateResponse(ShareLinkResponse? Link, LinkAccess DefaultAccess, int EmbedSites, bool RequirePublicLinkPassword = false, int? MaxExpiryDays = null);
