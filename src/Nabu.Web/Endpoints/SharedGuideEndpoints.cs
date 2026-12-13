using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Imaging;
using Nabu.Core.Pages;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SHR-02 and PRV-02: image addresses for the share-link viewer. Like the signed-in viewer's (ADR 0014), each request
/// checks the link again (a revoked link stops its images at once) and redirects to a freshly signed <c>/media</c>
/// URL whose audience is the link, never a person. It always leads to the flattened image: blur baked in.
/// ADR 0074: a page's link serves the page's files from addresses under the link, checked the same way, as a reader
/// gets them (the published version in a folder that requires approvals). PAG-02 (ADR 0080): they too redirect to a
/// signed <c>/media</c> URL whose audience is the link, for share links and embeds alike.
/// </summary>
internal static class SharedGuideEndpoints
{
    public static IEndpointRouteBuilder MapSharedGuideEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/s/{token}/steps/{stepId:guid}/image", StepImageAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.ShareLink)
            .ExcludeFromDescription()
            .WithName("SharedGuideStepImage");
        var block = app.MapGroup("/s/{token}/blocks/{blockId:guid}").AllowAnonymous().RequireRateLimiting(RateLimits.ShareLink).ExcludeFromDescription();
        block.MapGet("/image", (string token, Guid blockId, int? w, HttpContext context, SharingService sharing, PageReaders readers, Guides.ShareLinkUnlocks unlocks, GuideMediaService media, MediaUrlSigner signer, CancellationToken cancellationToken) =>
            BlockFileAsync(token, blockId, PageBlockKind.Image, context, sharing, readers, unlocks, media, signer, cancellationToken, w));
        block.MapGet("/video", (string token, Guid blockId, HttpContext context, SharingService sharing, PageReaders readers, Guides.ShareLinkUnlocks unlocks, GuideMediaService media, MediaUrlSigner signer, CancellationToken cancellationToken) =>
            BlockFileAsync(token, blockId, PageBlockKind.Video, context, sharing, readers, unlocks, media, signer, cancellationToken));
        block.MapGet("/file", (string token, Guid blockId, HttpContext context, SharingService sharing, PageReaders readers, Guides.ShareLinkUnlocks unlocks, GuideMediaService media, MediaUrlSigner signer, CancellationToken cancellationToken) =>
            BlockFileAsync(token, blockId, PageBlockKind.File, context, sharing, readers, unlocks, media, signer, cancellationToken));
        block.MapGet("/rows/{rowId:guid}/image", PinnedImageAsync);
        return app;
    }

    /// <summary>ADR 0074: the address of a page block's file through the page's share link.</summary>
    public static string? BlockFileUrl(string token, PageBlock block) => PageEndpoints.FileUrl($"/s/{token}", block);

    /// <summary>ADR 0074: the address of a pinned guide version's screenshot on a page, through the page's share link.</summary>
    public static string PinnedImagePath(string token, Guid blockId, Guid rowId, int size) =>
        GuideImageEndpoints.WithSize($"/s/{token}/blocks/{blockId}/rows/{rowId}/image", size);

    /// <summary>The page a link opens for this visitor now, with the link, or null.</summary>
    private static async Task<(Core.Pages.Page Page, Guid LinkId)?> LinkedPageAsync(string token, HttpContext context, SharingService sharing, Guides.ShareLinkUnlocks unlocks, CancellationToken cancellationToken)
    {
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        var link = await sharing.ResolveAsync(token, context.User.FindUserId(), unlocks.For(context), cancellationToken);
        return link is { Status: ShareLinkStatus.Open, Page: { } page } ? (page, link.LinkId) : null;
    }

    private static async Task<IResult> BlockFileAsync(
        string token,
        Guid blockId,
        PageBlockKind kind,
        HttpContext context,
        SharingService sharing,
        PageReaders readers,
        Guides.ShareLinkUnlocks unlocks,
        GuideMediaService media,
        MediaUrlSigner signer,
        CancellationToken cancellationToken,
        int? width = null)
    {
        if (await LinkedPageAsync(token, context, sharing, unlocks, cancellationToken) is not { } linked)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }

        // COL-04: a link is for readers. PAG-02 (ADR 0080): the signed URL is for the link, never a person.
        var block = await readers.BlockAsync(linked.Page, blockId, seesDraft: false, cancellationToken);
        return await PageEndpoints.RedirectToFileAsync(block, kind, linked.Page.Id, MediaAudience.ForLink(linked.LinkId), context, media, signer, cancellationToken, width);
    }

    private static async Task<IResult> PinnedImageAsync(
        string token,
        Guid blockId,
        Guid rowId,
        int? w,
        HttpContext context,
        SharingService sharing,
        Guides.ShareLinkUnlocks unlocks,
        NabuDbContext db,
        IPermissionService permissions,
        GuideReaders readers,
        PageReaders pageReaders,
        VersionService versions,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        if (await LinkedPageAsync(token, context, sharing, unlocks, cancellationToken) is not { } linked)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }

        return await PageEndpoints.ServePinnedImageAsync(new PinnedImageReader(linked.Page, SeesDraft: false, context.User.FindUserId()), blockId, rowId, w, context, db, permissions, readers, pageReaders, versions, media, cancellationToken);
    }

    /// <summary>The address of a step's image on the share-link viewer, at one of <see cref="RenditionSizes"/>.</summary>
    public static string StepImagePath(string token, Guid stepId, int size = RenditionSizes.Full) =>
        GuideImageEndpoints.WithSize($"/s/{token}/steps/{stepId}/image", size);

    private static async Task<Results<RedirectHttpResult, NotFound>> StepImageAsync(
        string token,
        Guid stepId,
        int? w,
        HttpContext context,
        SharingService sharing,
        GuideReaders readers,
        GuideMediaService media,
        Guides.ShareLinkUnlocks unlocks,
        CancellationToken cancellationToken)
    {
        // The redirect itself is never cached: the link is checked again next time.
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        var link = await sharing.ResolveAsync(token, context.User.FindUserId(), unlocks.For(context), cancellationToken);
        if (link is not { Status: ShareLinkStatus.Open, Guide: { } guide })
        {
            return TypedResults.NotFound();
        }

        // COL-04: a link is for readers: in a folder that requires approvals, it shows the published version.
        var step = await readers.StepAsync(guide, stepId, seesDraft: false, cancellationToken);
        var image = step is null ? null : await media.RenditionAsync(step, RenditionSizes.Parse(w), MediaAudience.ForLink(link.LinkId), cancellationToken);
        return image is null ? TypedResults.NotFound() : TypedResults.Redirect(image.Url);
    }
}
