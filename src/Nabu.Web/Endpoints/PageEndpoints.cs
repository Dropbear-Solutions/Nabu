using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// PAG-01 to PAG-05 (ADR 0059): pages and their blocks. Every route with a <c>{pageId}</c> checks the caller's level on
/// the page (404 for a page they cannot see, 403 for one they can only read). Files of a page are linked to at the
/// page's own addresses, which check access on every request and (ADR 0080) redirect to signed <c>/media</c> URLs.
/// </summary>
internal static class PageEndpoints
{
    public const string FilePart = "file";
    public const string RowVersionPart = "rowVersion";

    /// <summary>The largest upload request: the largest video, with room for the form around it.</summary>
    public static long MaxUploadBytes(PageOptions options) => Math.Max(options.MaxVideoBytes, options.MaxFileBytes) + (1024 * 1024);

    public static RouteGroupBuilder MapPageEndpoints(this RouteGroupBuilder api)
    {
        var pages = api.MapGroup("/pages").WithTags("Pages");
        pages.MapGet("/", ListAsync)
            .RequireAuthorization(Policies.LibraryReader)
            .RequireApiScope(ApiScopes.PagesRead)
            .WithName("ListPages")
            .WithSummary("The pages of the current workspace the caller can see, a page of pageSize (at most 100, default 100) at a time: page 1 first. Only those in folder when given; those with every word of q at the start of a word of their title or of a block's text, captions and file names (then anywhere below folder); owner, tag, favourites=true, status (active, draft, inreview, published, archived or all; active leaves out archived pages), from and to (when last updated) filter, and sort orders, as for guides (LIB-03 to LIB-07, EDT-12). The X-Total-Count header says how many there are in all. cursor (NFR-03) asks for the pages after an earlier answer's X-Next-Cursor header, in the same order; the header is left out on the last page and for sort=mostviewed, which pages through by number only. Guests get 404 (USR-07).");
        pages.MapGet("/templates", Templates)
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.PagesRead)
            .WithName("ListPageTemplates")
            .WithSummary("The templates a page can start from (PAG-05), in the caller's language: the built-in ones, then the workspace's own (workspace true), whose key is their ID.");
        pages.MapDelete("/templates/{templateId:guid}", DeleteTemplateAsync)
            .RequireAuthorization(Policies.WorkspaceAdmin)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("DeletePageTemplate")
            .WithSummary("PAG-05: deletes one of the workspace's own page templates (admins). Pages made from it do not change.");
        pages.MapPost("/", CreateAsync)
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("CreatePage")
            .WithSummary("Makes a page in folderId (the caller's own space when null) from template (blank by default).");
        pages.MapGet("/{pageId:guid}", GetAsync)
            .RequireAuthorization(Policies.PageView)
            .RequireApiScope(ApiScopes.PagesRead)
            .WithMetadata(new HoneyTraps.OpensItemAttribute()) // SEC-20
            .WithName("GetPage")
            .WithSummary("A page with its blocks in order. A guide block names its guide; the guide itself is read through the guide API, as the caller may read it.");
        pages.MapPatch("/{pageId:guid}", RenameAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("RenamePage")
            .WithSummary("Renames a page (title) and changes its status (Draft, Published, InReview or Archived); either may be left out. Send its rowVersion; 409 means someone else saved first. In a folder that requires approvals, a review publishes the page: Published and InReview are refused.");
        pages.MapDelete("/{pageId:guid}", DeleteAsync)
            .RequireAuthorization(Policies.PageManage)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("DeletePage")
            .WithSummary("Moves a page to the trash. Answers with the trash entry (trashEntryId), which POST /api/v1/trash/{entryId}/restore restores.");
        pages.MapPost("/{pageId:guid}/blocks", AddBlockAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("AddPageBlock")
            .WithSummary("Adds a block after afterBlockId (first when null): Heading (text, level 2 or 3), Text (html), Callout (html, calloutStyle Tip, Note, Warning or Danger), Divider, Guide (guideId, and guideVersion to pin it to a version), Video (videoUrl of YouTube or Vimeo, or upload an MP4 next), Image or File (upload next).");
        pages.MapPut("/{pageId:guid}/blocks/order", ReorderAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("ReorderPageBlocks")
            .WithSummary("Puts the blocks in the order of blockIds, which must list every block once.");
        pages.MapPatch("/{pageId:guid}/blocks/{blockId:guid}", UpdateBlockAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("UpdatePageBlock")
            .WithSummary("Changes a block: a heading's text and level, a text's html, a callout's html and calloutStyle, a guide block's guideId and guideVersion (a version number pins it, 0 shows the guide live again), a video's videoUrl, a caption or alternative text (text). Send its rowVersion.");
        pages.MapDelete("/{pageId:guid}/blocks/{blockId:guid}", DeleteBlockAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("DeletePageBlock")
            .WithSummary("Removes a block (query rowVersion required).");
        pages.MapGet("/{pageId:guid}/guides/{guideId:guid}/versions", PinnableVersionsAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListPinnablePageGuideVersions")
            .WithSummary("PAG-03: the versions of a guide that the caller may pin a block of this page to, newest first: any version for someone who can edit the guide, and only versions published to its readers otherwise.");
        pages.MapPut("/{pageId:guid}/tags", SetTagsAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("SetPageTags")
            .WithSummary("LIB-04: gives the page exactly these tags. Names that are not tags yet become tags (Editors and above).");
        pages.MapPut("/{pageId:guid}/favourite", (HttpContext context, FavouriteService favourites, CancellationToken cancellationToken) => SetFavouriteAsync(context, favourites, true, cancellationToken))
            .RequireAuthorization(Policies.PageView)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("AddPageFavourite")
            .WithSummary("LIB-07: marks the page as one of the caller's favourites.");
        pages.MapDelete("/{pageId:guid}/favourite", (HttpContext context, FavouriteService favourites, CancellationToken cancellationToken) => SetFavouriteAsync(context, favourites, false, cancellationToken))
            .RequireAuthorization(Policies.PageView)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("RemovePageFavourite")
            .WithSummary("LIB-07: takes the page off the caller's favourites.");
        pages.MapPut("/{pageId:guid}/folder", MoveAsync)
            .RequireAuthorization(Policies.PageManage)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("MovePage")
            .WithSummary("LIB-03: moves the page into another folder. Manage on the page and the right to add to the folder are needed.");
        pages.MapPost("/{pageId:guid}/template", SaveTemplateAsync)
            .RequireAuthorization(Policies.PageView)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("SavePageAsTemplate")
            .WithSummary("PAG-05: saves the page, as it is now, as a template of the workspace (admins), with a name (the page's title when empty) and a description.");
        // EDT-12 (ADR 0074): versions, for the people who can edit the page, as for guides.
        var versions = pages.MapGroup("/{pageId:guid}/versions").RequireAuthorization(Policies.PageEdit);
        versions.MapGet("/", ListVersionsAsync)
            .RequireApiScope(ApiScopes.PagesRead)
            .WithName("ListPageVersions")
            .WithSummary("The page's versions, newest first: automatic ones (after 10 quiet minutes of editing), named ones, those made when it was published, and those made around a restore (EDT-12).");
        versions.MapPost("/", SaveVersionAsync)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("SavePageVersion")
            .WithSummary("Keeps the page as it is now as a version, with a name or without one; versions kept this way are never thinned out.");
        versions.MapGet("/{number:int}", VersionAsync)
            .RequireApiScope(ApiScopes.PagesRead)
            .WithName("GetPageVersion")
            .WithSummary("A version of the page: its title and blocks as they were.");
        versions.MapGet("/{number:int}/diff", CompareVersionsAsync)
            .RequireApiScope(ApiScopes.PagesRead)
            .WithName("ComparePageVersions")
            .WithSummary("Compares a version with version `with`, or with the page as it is now when `with` is left out: the title and every block (added, removed, moved, changed), texts word by word, and links to the images that changed (EDT-12).");
        versions.MapPatch("/{number:int}", RenameVersionAsync)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("RenamePageVersion")
            .WithSummary("Names a version, or renames it. An automatic version that gets a name is kept for good.");
        versions.MapPost("/{number:int}/restore", RestoreVersionAsync)
            .RequireApiScope(ApiScopes.PagesWrite)
            .WithName("RestorePageVersion")
            .WithSummary("Makes the page as the version was: its title and blocks, with their files. The page as it was is kept as a version first, and the restore makes a new version.");
        pages.MapPost("/{pageId:guid}/blocks/{blockId:guid}/file", UploadAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.PagesWrite)
            .RequireRateLimiting(Security.RateLimits.Upload)
            .Accepts<IFormFile>("multipart/form-data")
            .WithName("UploadPageBlockFile")
            .WithSummary("The file of an image (PNG, JPEG or WebP), file or video (MP4) block: form part 'file' and form field 'rowVersion'.");
        return api;
    }

    /// <summary>
    /// PAG-02: the page's own addresses of its files, for the browser. Each checks the page permission and (SEC-15,
    /// ADR 0080) redirects to a signed <c>/media</c> URL for the person, which checks it again on every request.
    /// </summary>
    public static IEndpointRouteBuilder MapPageFileEndpoints(this IEndpointRouteBuilder app)
    {
        var page = app.MapGroup("/pages/{pageId:guid}/blocks/{blockId:guid}").ExcludeFromDescription().RequireAuthorization(Policies.PageView);
        page.MapGet("/image", (Guid blockId, int? w, HttpContext context, PageReaders readers, GuideMediaService media, MediaUrlSigner signer, CancellationToken cancellationToken) =>
            ServeAsync(blockId, PageBlockKind.Image, context, readers, media, signer, cancellationToken, w));
        page.MapGet("/video", (Guid blockId, HttpContext context, PageReaders readers, GuideMediaService media, MediaUrlSigner signer, CancellationToken cancellationToken) =>
            ServeAsync(blockId, PageBlockKind.Video, context, readers, media, signer, cancellationToken));
        page.MapGet("/file", (Guid blockId, HttpContext context, PageReaders readers, GuideMediaService media, MediaUrlSigner signer, CancellationToken cancellationToken) =>
            ServeAsync(blockId, PageBlockKind.File, context, readers, media, signer, cancellationToken));
        page.MapGet("/rows/{rowId:guid}/image", PinnedImageAsync);

        // EDT-12 (ADR 0074, amended): the image of a block as a version keeps it, for comparisons; for editors, as versions are.
        app.MapGet("/pages/{pageId:guid}/versions/{number:int}/blocks/{blockId:guid}/image", VersionImageAsync)
            .ExcludeFromDescription()
            .RequireAuthorization(Policies.PageEdit)
            .WithName("PageVersionImage");
        return app;
    }

    /// <summary>EDT-12 (ADR 0074, amended): the address of a block's image as version <paramref name="number"/> keeps it.</summary>
    public static string VersionImagePath(Guid pageId, int number, Guid blockId, int size) =>
        GuideImageEndpoints.WithSize(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"/pages/{pageId}/versions/{number}/blocks/{blockId}/image"), size);

    private static async Task<IResult> VersionImageAsync(
        int number,
        Guid blockId,
        int? w,
        HttpContext context,
        PageVersionService versions,
        IBlobStore blobs,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        var block = await versions.BlockAsync(context.GetPageAccess().Page.Id, number, blockId, cancellationToken);
        return await StreamVersionImageAsync(block, w, context, blobs, media, cancellationToken);
    }

    /// <summary>
    /// EDT-12 (ADR 0074, amended): streams the image of a block as a page version keeps it, to an editor of the page, from
    /// this address, which checks access on every request. Unlike a current block's file (ADR 0080), it is not handed
    /// to a signed <c>/media</c> URL: that URL only serves files still on the page, and an older version's may not be.
    /// GEN-07: an image asked for at a width it is wider than is served as a rendition of that size.
    /// </summary>
    private static async Task<IResult> StreamVersionImageAsync(
        PageBlock? block,
        int? width,
        HttpContext context,
        IBlobStore blobs,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        if (block is null || block.Kind != PageBlockKind.Image || block.FileKey is not { } key)
        {
            return Results.NotFound();
        }

        var size = Core.Imaging.RenditionSizes.Effective(Core.Imaging.RenditionSizes.Parse(width), block.Width ?? 0);
        if (size != Core.Imaging.RenditionSizes.Full)
        {
            if (await media.EnsureRenditionAsync(block, size, cancellationToken) is not { } rendition)
            {
                return Results.NotFound();
            }

            key = rendition.BlobKey;
        }

        if (await blobs.OpenReadAsync(key, cancellationToken) is not { } stream)
        {
            return Results.NotFound();
        }

        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.Stream(stream, "image/webp");
    }

    /// <summary>
    /// PAG-03 (ADR 0074): the address of a screenshot of the guide version a block is pinned to, at one of
    /// <see cref="Core.Imaging.RenditionSizes"/>.
    /// </summary>
    public static string PinnedImagePath(Guid pageId, Guid blockId, Guid rowId, int size) =>
        GuideImageEndpoints.WithSize($"/pages/{pageId}/blocks/{blockId}/rows/{rowId}/image", size);

    /// <summary>
    /// PAG-03 (ADR 0074): a screenshot of the guide version a block is pinned to, flattened (PRV-02), for a reader of the
    /// page who may read that version (<see cref="GuideReaders.VersionAsync"/>); 404 otherwise, and for a screenshot
    /// that blurs were flattened into since (PRV-07). The page's address checks access every time and (ADR 0080)
    /// redirects to a signed <c>/media</c> URL for the person and the guide, which checks the guide permission again.
    /// </summary>
    private static Task<IResult> PinnedImageAsync(
        Guid blockId,
        Guid rowId,
        int? w,
        HttpContext context,
        NabuDbContext db,
        IPermissionService permissions,
        GuideReaders readers,
        PageReaders pageReaders,
        VersionService versions,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        var access = context.GetPageAccess();
        return ServePinnedImageAsync(new PinnedImageReader(access.Page, access.CanEdit, access.UserId), blockId, rowId, w, context, db, permissions, readers, pageReaders, versions, media, cancellationToken);
    }

    /// <summary>
    /// The screenshot of a pinned guide version for <paramref name="reader"/>: someone who reads the page through its
    /// own address, or (SHR-02 for pages, ADR 0074) through its share link, signed in or not; the guide's own
    /// permission decides, so nobody gets a guide through a page they could not read in Nabu.
    /// </summary>
    internal static async Task<IResult> ServePinnedImageAsync(
        PinnedImageReader reader,
        Guid blockId,
        Guid rowId,
        int? w,
        HttpContext context,
        NabuDbContext db,
        IPermissionService permissions,
        GuideReaders readers,
        PageReaders pageReaders,
        VersionService versions,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(context);

        // The redirect itself is never cached: access is checked again next time.
        context.Response.Headers.CacheControl = "no-store";
        var block = await pageReaders.BlockAsync(reader.Page, blockId, reader.SeesDraft, cancellationToken);
        if (block is not { Kind: PageBlockKind.Guide, GuideId: { } guideId } || reader.UserId is not { } userId)
        {
            return Results.NotFound();
        }

        var level = await permissions.GetLevelAsync(userId, ItemRef.Guide(guideId), cancellationToken);
        var guide = level >= AccessLevel.View ? await db.Guides.AsNoTracking().SingleOrDefaultAsync(g => g.Id == guideId && g.DeletedUtc == null, cancellationToken) : null;

        // PAG-03 (ADR 0080): a live block shows the version its guide's readers get, for everyone: the one published last
        // in a folder that requires approvals. Elsewhere a live block shows the guide itself, whose images are its own.
        var number = block.GuideVersionNumber
            ?? (guide is not null && await readers.PinnedAsync(guide, cancellationToken) ? guide.PublishedVersionNumber : null);
        if (guide is null
            || number is not { } shownNumber
            || await readers.VersionAsync(guide, shownNumber, level >= AccessLevel.Edit, cancellationToken) is null
            || await versions.ImageAsync(guideId, shownNumber, rowId, cancellationToken) is not { } shown)
        {
            return Results.NotFound();
        }

        // The row as the version had it; never saved. The guide's own permission decides, so the URL names the guide.
        var step = new Core.Guides.Step { Id = rowId, GuideId = guideId, ImageBlobKey = shown.Key, ImageWidth = shown.Width, ImageHeight = shown.Height, ViewJson = shown.ViewJson };
        var image = await media.RenditionAsync(step, Core.Imaging.RenditionSizes.Parse(w), MediaAudience.ForUser(userId), cancellationToken);
        return image is null ? Results.NotFound() : Results.Redirect(image.Url);
    }

    /// <summary>The address of a block's file on its page; the row version makes the browser fetch it again after a change.</summary>
    public static string? FileUrl(Guid pageId, PageBlock block) => FileUrl($"/pages/{pageId}", block);

    /// <summary>
    /// GEN-07 (ADR 0074): the address of an image block's image under <paramref name="prefix"/> at one of
    /// <see cref="Core.Imaging.RenditionSizes"/>: the image itself at full size, a smaller rendition otherwise.
    /// </summary>
    internal static string? ImageUrl(string prefix, PageBlock block, int size)
    {
        var url = FileUrl(prefix, block);
        return url is null || size == Core.Imaging.RenditionSizes.Full
            ? url
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{url}&w={size}");
    }

    /// <summary>The address of a block's file under <paramref name="prefix"/>: a page's own, or (ADR 0074) a share link's.</summary>
    internal static string? FileUrl(string prefix, PageBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var part = block.Kind switch
        {
            PageBlockKind.Image => "image",
            PageBlockKind.Video when block.VideoProvider == VideoProvider.Upload => "video",
            PageBlockKind.File => "file",
            _ => null,
        };
        return part is null || block.FileKey is null
            ? null
            : $"{prefix}/blocks/{block.Id}/{part}?v={Uri.EscapeDataString(Convert.ToBase64String(block.RowVersion))}";
    }

    /// <summary>
    /// PAG-02 and SEC-15 (ADR 0080): a block's file for the person reading the page, through a signed <c>/media</c> URL
    /// (<see cref="RedirectToFileAsync"/>).
    /// </summary>
    private static async Task<IResult> ServeAsync(
        Guid blockId,
        PageBlockKind kind,
        HttpContext context,
        PageReaders readers,
        GuideMediaService media,
        MediaUrlSigner signer,
        CancellationToken cancellationToken,
        int? width = null)
    {
        // COL-04 (ADR 0074): a reader of a page in a folder that requires approvals gets the published version's files only.
        var access = context.GetPageAccess();
        var block = await readers.BlockAsync(access.Page, blockId, access.CanEdit, cancellationToken);
        return await RedirectToFileAsync(block, kind, access.Page.Id, MediaAudience.ForUser(access.UserId), context, media, signer, cancellationToken, width);
    }

    /// <summary>
    /// PAG-02 and SEC-15 (ADR 0080): redirects to a signed <c>/media</c> URL for the file of <paramref name="block"/>
    /// (found for its reader, or 404), issued to <paramref name="audience"/> and naming the page, as guide images are
    /// (ADR 0027). The media endpoint checks on every request that the audience can still read the page and that the
    /// file is still on it (<see cref="PageMediaAuthorizer"/>); it shows images and videos inline, videos answer range
    /// requests so players can seek, and any other file only ever downloads, with its name. Nothing is sniffed.
    /// GEN-07 (ADR 0074): an image asked for at a <paramref name="width"/> it is wider than is served as a rendition of
    /// that size, made first if it was not made in the background yet; at its own width or more, as itself.
    /// </summary>
    internal static async Task<IResult> RedirectToFileAsync(
        PageBlock? block,
        PageBlockKind kind,
        Guid pageId,
        MediaAudience audience,
        HttpContext context,
        GuideMediaService media,
        MediaUrlSigner signer,
        CancellationToken cancellationToken,
        int? width = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(signer);

        // The redirect itself is never cached: access is checked again next time.
        context.Response.Headers.CacheControl = "no-store";
        if (block is null || block.Kind != kind || block.FileKey is not { } key
            || (kind == PageBlockKind.Video && block.VideoProvider != VideoProvider.Upload))
        {
            return Results.NotFound();
        }

        var size = kind == PageBlockKind.Image
            ? Core.Imaging.RenditionSizes.Effective(Core.Imaging.RenditionSizes.Parse(width), block.Width ?? 0)
            : Core.Imaging.RenditionSizes.Full;
        if (size != Core.Imaging.RenditionSizes.Full)
        {
            if (await media.EnsureRenditionAsync(block, size, cancellationToken) is not { } rendition)
            {
                return Results.NotFound();
            }

            key = rendition.BlobKey;
        }

        return Results.Redirect(signer.CreateUrl(key, audience, MediaContext.ForPage(pageId)));
    }

    private static async Task<Results<Ok<IReadOnlyList<PageSummaryResponse>>, ForbidHttpResult, ValidationProblem>> ListAsync(
        Guid? folder,
        string? q,
        Guid? owner,
        Guid? tag,
        bool? favourites,
        string? status,
        DateTime? from,
        DateTime? to,
        string? sort,
        int? page,
        int? pageSize,
        string? cursor,
        HttpContext context,
        CurrentWorkspace current,
        PageService pages,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (!GuideEndpoints.TryParseSort(sort, out var order))
        {
            return Invalid(l["Sort by newest, oldest, name, namedescending, created, createdoldest or mostviewed."], "sort");
        }

        // EDT-12 (ADR 0074): pages have a status, filtered as guides' is.
        if (!GuideEndpoints.TryParseStatus(status, out var statusFilter))
        {
            return Invalid(l["Status is active, draft, inreview, published, archived or all."], "status");
        }

        if (!GuideEndpoints.TryParseCursor(cursor, order, ordered: true, l, out var after, out var cursorError))
        {
            return Invalid(cursorError, "cursor");
        }

        var query = new LibraryQuery(
            q, order, page ?? 1, pageSize ?? PageService.ListLimit, folder, favourites == true, owner, null, tag, statusFilter,
            from?.ToUniversalTime(), to?.ToUniversalTime(), After: after);
        var list = await pages.ListAsync(session.WorkspaceId, session.UserId, session.Role, query, cancellationToken);
        context.Response.Headers["X-Total-Count"] = list.Total.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // NFR-03 (ADR 0080): the answer stays a list; where the next page starts comes in a header.
        if (list.Next is { } next)
        {
            context.Response.Headers["X-Next-Cursor"] = next.Encode();
        }

        return TypedResults.Ok<IReadOnlyList<PageSummaryResponse>>([.. list.Items.Select(row => new PageSummaryResponse(
            row.Id, row.Title, row.FolderId, new PersonResponse(row.OwnerId, row.OwnerName), row.UpdatedUtc, row.Permission)
        {
            Tags = [.. row.Tags.Select(TagResponse.From)],
            IsFavourite = row.IsFavourite,
            Status = row.Status,
        })]);
    }

    private static async Task<Results<Ok<IReadOnlyList<TagResponse>>, ValidationProblem>> SetTagsAsync(
        SetTagsRequest request,
        HttpContext context,
        TagService tags,
        CancellationToken cancellationToken)
    {
        var result = await tags.SetTagsAsync(context.GetPageAccess(), request.Tags ?? [], cancellationToken);
        return result.Succeeded
            ? TypedResults.Ok<IReadOnlyList<TagResponse>>([.. result.Value!.Select(TagResponse.From)])
            : Invalid(result.Error!, "tags");
    }

    private static async Task<NoContent> SetFavouriteAsync(HttpContext context, FavouriteService favourites, bool favourite, CancellationToken cancellationToken)
    {
        await favourites.SetAsync(context.GetPageAccess(), favourite, cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem>> MoveAsync(MoveGuideRequest request, HttpContext context, FolderCommands folders, CancellationToken cancellationToken)
    {
        var result = await folders.MoveItemAsync(context.GetPageAccess(), request.FolderId, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.NoContent(),
            LibraryOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!, "folderId"),
        };
    }

    private static async Task<Ok<IReadOnlyList<PinnableVersionResponse>>> PinnableVersionsAsync(Guid guideId, HttpContext context, PageService pages, CancellationToken cancellationToken)
    {
        var versions = await pages.PinnableVersionsAsync(context.GetPageAccess(), guideId, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<PinnableVersionResponse>>([.. versions.Select(v => new PinnableVersionResponse(v.Number, v.Kind, v.Name, v.CreatedUtc, v.Title, v.Published))]);
    }

    private static async Task<Results<Ok<IReadOnlyList<PageTemplateResponse>>, ForbidHttpResult>> Templates(
        CurrentWorkspace current,
        PageTemplateService templates,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var own = await templates.ListAsync(session.WorkspaceId, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<PageTemplateResponse>>(
        [
            .. PageTemplates.All(l).Select(t => new PageTemplateResponse(t.Key, t.Name, t.Description)),
            .. own.Select(t => new PageTemplateResponse(t.Id.ToString(), t.Name, t.Description, Workspace: true)),
        ]);
    }

    private static async Task<Results<Created<PageTemplateResponse>, ValidationProblem, ForbidHttpResult>> SaveTemplateAsync(
        SavePageTemplateRequest request,
        HttpContext context,
        PageTemplateService templates,
        CancellationToken cancellationToken)
    {
        // PAG-05: the page check comes first (404 for a page the caller cannot see), then the admin check.
        var access = context.GetPageAccess();
        if (!Core.Workspaces.WorkspacePermissions.CanManageSettings(access.Role))
        {
            return TypedResults.Forbid();
        }

        var saved = await templates.SaveAsync(access, request.Name, request.Description, cancellationToken);
        if (!saved.Succeeded)
        {
            return Invalid(saved.Error!);
        }

        var template = saved.Value!;
        return TypedResults.Created("/api/v1/pages/templates", new PageTemplateResponse(template.Id.ToString(), template.Name, template.Description, Workspace: true));
    }

    private static async Task<Results<NoContent, NotFound, ForbidHttpResult>> DeleteTemplateAsync(
        Guid templateId,
        CurrentWorkspace current,
        PageTemplateService templates,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var result = await templates.DeleteAsync(session.WorkspaceId, session.UserId, session.Role, templateId, cancellationToken);
        return result.Succeeded ? TypedResults.NoContent() : TypedResults.NotFound();
    }

    private static async Task<Results<Created<PageResponse>, ValidationProblem, ForbidHttpResult>> CreateAsync(
        CreatePageRequest request,
        CurrentWorkspace current,
        PageService pages,
        IPermissionService permissions,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var created = await pages.CreateAsync(session.WorkspaceId, session.UserId, session.Role, request.Title, request.FolderId, request.Template, cancellationToken);
        if (!created.Succeeded)
        {
            return Invalid(created.Error!);
        }

        var access = await permissions.FindPageAsync(created.Value!.Id, session.UserId, cancellationToken)
            ?? throw new InvalidOperationException("A page that was just created could not be loaded.");
        return TypedResults.Created($"/api/v1/pages/{access.Page.Id}", await ToResponseAsync(access, pages, cancellationToken));
    }

    private static async Task<Results<Ok<PageResponse>, NotFound>> GetAsync(HttpContext context, PageService pages, PageReaders readers, CancellationToken cancellationToken)
    {
        // COL-04 (ADR 0074): readers of a page in a folder that requires approvals get its published version, and 404
        // while none was approved.
        var access = context.GetPageAccess();
        return await readers.ReadAsync(access.Page, access.CanEdit, cancellationToken) is { } readable
            ? TypedResults.Ok(await ToResponseAsync(access, pages, cancellationToken, readable))
            : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<PageSavedResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> RenameAsync(
        RenamePageRequest request,
        HttpContext context,
        PageService pages,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(request.RowVersion, out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the page you are changing."], "rowVersion");
        }

        var access = context.GetPageAccess();
        var result = await pages.UpdateAsync(access, request.Title, request.Status, rowVersion, cancellationToken);
        return result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Ok(new PageSavedResponse(Convert.ToBase64String(result.PageRowVersion!), access.Page.Title) { Status = access.Page.Status }),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!, request.Status is not null && request.Title is null ? "status" : "title"),
        };
    }

    private static async Task<Ok<IReadOnlyList<VersionResponse>>> ListVersionsAsync(HttpContext context, PageVersionService versions, CancellationToken cancellationToken)
    {
        var list = await versions.ListAsync(context.GetPageAccess().Page.Id, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<VersionResponse>>([.. list.Select(ToVersionResponse)]);
    }

    private static async Task<Results<Created<VersionResponse>, ValidationProblem>> SaveVersionAsync(
        SaveVersionRequest request,
        HttpContext context,
        PageVersionService versions,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        // EDT-12: the name is optional when saving, as for guides.
        if (VersionEndpoints.Validate(request.Name, l, required: false) is { } invalid)
        {
            return invalid;
        }

        var access = context.GetPageAccess();
        var version = await versions.SaveNamedAsync(access, request.Name, cancellationToken);
        if (version is null)
        {
            return Invalid(l["The page could not be saved as a version."], "name");
        }

        var saved = (await versions.ListAsync(access.Page.Id, cancellationToken)).First(v => v.Number == version.Number);
        return TypedResults.Created($"/api/v1/pages/{access.Page.Id}/versions/{version.Number}", ToVersionResponse(saved));
    }

    private static async Task<Results<Ok<PageVersionResponse>, NotFound>> VersionAsync(int number, HttpContext context, PageVersionService versions, CancellationToken cancellationToken)
    {
        var pageId = context.GetPageAccess().Page.Id;
        if (await versions.ReadAsync(pageId, number, cancellationToken) is not { } snapshot)
        {
            return TypedResults.NotFound();
        }

        // Blocks nobody saves: their files are served from the versions' own files only once restored.
        var blocks = snapshot.ToBlocks(pageId, DateTime.UnixEpoch, keepIds: true);
        return TypedResults.Ok(new PageVersionResponse(number, snapshot.Title, [.. blocks.Select(b => ToBlockResponse(pageId, b) with { FileUrl = null })]));
    }

    private static async Task<Results<Ok<PageVersionDiffResponse>, NotFound>> CompareVersionsAsync(
        int number,
        int? with,
        HttpContext context,
        PageVersionService versions,
        CancellationToken cancellationToken)
    {
        var pageId = context.GetPageAccess().Page.Id;
        if (await versions.CompareAsync(pageId, number, with, cancellationToken) is not { } diff)
        {
            return TypedResults.NotFound();
        }

        string Image(int? version, Guid blockId) => version is { } n
            ? VersionImagePath(pageId, n, blockId, VersionEndpoints.CompareImageSize)
            : GuideImageEndpoints.WithSize($"/pages/{pageId}/blocks/{blockId}/image", VersionEndpoints.CompareImageSize);
        var blocks = diff.Blocks.Select(b =>
        {
            // Images are linked only where they matter to the comparison, as screenshots are for guides.
            var shown = b.FileChanged || b.Change is RowChange.Added or RowChange.Removed;
            return new PageBlockDiffResponse(
                b.Id,
                b.Change,
                b.Kind,
                b.Text.Spans,
                b.FormattingChanged,
                b.FileChanged,
                b.ContentChanged,
                shown && b.HasBeforeImage ? Image(number, b.Id) : null,
                shown && b.HasAfterImage ? Image(with, b.Id) : null,
                b.BeforeStyle,
                b.AfterStyle);
        });
        return TypedResults.Ok(new PageVersionDiffResponse(number, with, diff.Changed, diff.Title.Spans, [], [.. blocks]));
    }

    private static async Task<Results<NoContent, ValidationProblem, NotFound>> RenameVersionAsync(
        int number,
        SaveVersionRequest request,
        HttpContext context,
        PageVersionService versions,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Invalid(l["Name the version."], "name");
        }

        return await versions.RenameAsync(context.GetPageAccess().Page.Id, number, request.Name, cancellationToken) ? TypedResults.NoContent() : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<PageRestoredResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> RestoreVersionAsync(
        int number,
        HttpContext context,
        PageVersionService versions,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = context.GetPageAccess();
        var result = await versions.RestoreAsync(access, number, cancellationToken);
        return result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Ok(new PageRestoredResponse(result.Number!.Value, Convert.ToBase64String(access.Page.RowVersion))),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            _ => Invalid(result.Error!),
        };
    }

    private static VersionResponse ToVersionResponse(PageVersionSummary v) =>
        new(v.Number, v.Kind, v.Name, v.AuthorId, v.AuthorName, v.CreatedUtc, v.Title, v.BlockCount, v.RestoredNumber);

    private static async Task<Results<Ok<TrashedResponse>, ValidationProblem>> DeleteAsync(HttpContext context, TrashService trash, CancellationToken cancellationToken)
    {
        var result = await trash.DeletePageAsync(context.GetPageAccess(), cancellationToken);
        return result.Succeeded && result.Value is { } entry ? TypedResults.Ok(new TrashedResponse(entry)) : Invalid(result.Error ?? string.Empty);
    }

    private static async Task<Results<Created<PageBlocksResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> AddBlockAsync(
        AddPageBlockRequest request,
        HttpContext context,
        PageService pages,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (request.Kind is not { } kind)
        {
            return Invalid(l["Unknown kind of block."], "kind");
        }

        var access = context.GetPageAccess();
        var result = await pages.AddBlockAsync(access, new NewBlock(request.AfterBlockId, kind, request.Html, request.Text, request.Level, request.GuideId, request.VideoUrl, request.CalloutStyle, request.GuideVersion), cancellationToken);
        return result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Created($"/api/v1/pages/{access.Page.Id}", ToBlocksResponse(access.Page.Id, result)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            _ => Invalid(result.Error!),
        };
    }

    private static async Task<Results<Ok<PageBlocksResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> UpdateBlockAsync(
        Guid blockId,
        UpdatePageBlockRequest request,
        HttpContext context,
        PageService pages,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(request.RowVersion, out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the block you are changing."], "rowVersion");
        }

        var access = context.GetPageAccess();
        var result = await pages.UpdateBlockAsync(access, blockId, rowVersion, new BlockChanges(request.Html, request.Text, request.Level, request.GuideId, request.VideoUrl, request.CalloutStyle, request.GuideVersion), cancellationToken);
        return Answer(access.Page.Id, result, l);
    }

    private static async Task<Results<Ok<PageBlocksResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> DeleteBlockAsync(
        Guid blockId,
        string? rowVersion,
        HttpContext context,
        PageService pages,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(rowVersion, out var version))
        {
            return Invalid(l["Send the rowVersion of the block you are changing."], "rowVersion");
        }

        var access = context.GetPageAccess();
        return Answer(access.Page.Id, await pages.DeleteBlockAsync(access, blockId, version, cancellationToken), l);
    }

    private static async Task<Results<Ok<PageBlocksResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> ReorderAsync(
        ReorderPageBlocksRequest request,
        HttpContext context,
        PageService pages,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = context.GetPageAccess();
        return Answer(access.Page.Id, await pages.ReorderAsync(access, request.BlockIds ?? [], cancellationToken), l);
    }

    private static async Task<Results<Ok<PageBlocksResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> UploadAsync(
        Guid blockId,
        HttpContext context,
        PageService pages,
        Microsoft.Extensions.Options.IOptions<PageOptions> options,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false })
        {
            limit.MaxRequestBodySize = MaxUploadBytes(options.Value);
        }

        if (!context.Request.HasFormContentType)
        {
            return Invalid(l["Send the file as multipart form data."], FilePart);
        }

        var form = await context.Request.ReadFormAsync(new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = MaxUploadBytes(options.Value) }, cancellationToken);
        if (form.Files.GetFile(FilePart) is not { } file || file.Length == 0)
        {
            return Invalid(l["Choose a file."], FilePart);
        }

        if (!GuideEndpoints.TryDecodeRowVersion(form[RowVersionPart], out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the block you are changing."], RowVersionPart);
        }

        var access = context.GetPageAccess();
        await using var stream = file.OpenReadStream();
        return Answer(access.Page.Id, await pages.UploadAsync(access, blockId, rowVersion, stream, file.Length, file.FileName, cancellationToken), l);
    }

    private static Results<Ok<PageBlocksResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>> Answer(Guid pageId, PageResult result, IStringLocalizer l) =>
        result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Ok(ToBlocksResponse(pageId, result)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            _ => Invalid(result.Error!),
        };

    private static async Task<PageResponse> ToResponseAsync(PageAccess access, PageService pages, CancellationToken cancellationToken, ReadablePage? readable = null)
    {
        var page = access.Page;
        var blocks = readable?.Blocks ?? await pages.BlocksAsync(page.Id, cancellationToken);
        var (tags, favourite) = await pages.TagsAndFavouriteAsync(access, cancellationToken);
        return new PageResponse(
            page.Id,
            page.WorkspaceId,
            page.FolderId,
            readable?.Title ?? page.Title,
            page.OwnerId,
            page.CreatedUtc,
            readable?.UpdatedUtc ?? page.UpdatedUtc,
            Convert.ToBase64String(page.RowVersion),
            access.Level,
            [.. blocks.Select(b => ToBlockResponse(page.Id, b))])
        {
            Tags = [.. tags.Select(TagResponse.From)],
            IsFavourite = favourite,
            Status = page.Status,
            PublishedVersionNumber = page.PublishedVersionNumber,
            ShownVersionNumber = readable?.PublishedNumber,
        };
    }

    private static PageBlocksResponse ToBlocksResponse(Guid pageId, PageResult result) => new(
        result.Block is { } block ? ToBlockResponse(pageId, block) : null,
        [.. (result.Blocks ?? []).Select(b => ToBlockResponse(pageId, b))],
        result.PageRowVersion is { } version ? Convert.ToBase64String(version) : null);

    internal static PageBlockResponse ToBlockResponse(Guid pageId, PageBlock b) => new(
        b.Id,
        b.Kind,
        b.Html,
        b.Text,
        b.Level,
        b.GuideId,
        b.GuideVersionNumber,
        b.CalloutStyle,
        b.VideoProvider,
        b.VideoId,
        b.VideoProvider is { } provider && provider != VideoProvider.Upload && b.VideoId is { } videoId ? VideoLinks.WatchUrl(provider, videoId) : null,
        FileUrl(pageId, b),
        b.FileName,
        b.FileSize,
        b.Width,
        b.Height,
        Convert.ToBase64String(b.RowVersion));

    private static ProblemDetails Conflict(string detail, IStringLocalizer l) => new()
    {
        Status = StatusCodes.Status409Conflict,
        Title = l["Someone else changed this in the meantime."],
        Detail = detail,
    };

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

internal sealed record CreatePageRequest(string? Title, Guid? FolderId, string? Template);

/// <summary>ADR 0074: <c>status</c> is Draft, Published, InReview or Archived; a field left out is left as it is.</summary>
internal sealed record RenamePageRequest(string? RowVersion, string? Title, GuideStatus? Status = null);

/// <summary>PAG-01: <c>kind</c> is Heading, Text, Callout, Divider, Guide, Video, Image or File.</summary>
/// <summary>PAG-03: <c>guideVersion</c> pins a guide block to one of the guide's versions.</summary>
internal sealed record AddPageBlockRequest(Guid? AfterBlockId, PageBlockKind? Kind, string? Html, string? Text, int? Level, Guid? GuideId, string? VideoUrl, CalloutStyle? CalloutStyle = null, int? GuideVersion = null);

/// <summary>PAG-03: <c>guideVersion</c> pins a guide block to one of the guide's versions, and 0 shows the guide live again.</summary>
internal sealed record UpdatePageBlockRequest(string? RowVersion, string? Html, string? Text, int? Level, Guid? GuideId, string? VideoUrl, CalloutStyle? CalloutStyle = null, int? GuideVersion = null);

/// <summary>PAG-03: a version of a guide a page can be pinned to; <c>published</c> when the guide's readers were given it.</summary>
internal sealed record PinnableVersionResponse(int Number, GuideVersionKind Kind, string? Name, DateTime CreatedUtc, string Title, bool Published);

internal sealed record ReorderPageBlocksRequest(IReadOnlyList<Guid>? BlockIds);

internal sealed record PageSummaryResponse(Guid Id, string Title, Guid FolderId, PersonResponse Owner, DateTime UpdatedUtc, AccessLevel Permission)
{
    /// <summary>LIB-04 (ADR 0074): the page's tags, by name.</summary>
    public IReadOnlyList<TagResponse> Tags { get; init; } = [];

    /// <summary>LIB-07 (ADR 0074): whether the page is one of the caller's favourites.</summary>
    public bool IsFavourite { get; init; }

    /// <summary>EDT-12 (ADR 0074): Draft, Published, InReview or Archived.</summary>
    public GuideStatus Status { get; init; }
}

/// <summary>PAG-05: a template; <paramref name="Workspace"/> for one of the workspace's own, whose key is its ID.</summary>
internal sealed record PageTemplateResponse(string Key, string Name, string Description, bool Workspace = false);

internal sealed record SavePageTemplateRequest(string? Name, string? Description);

/// <summary>EDT-12 (ADR 0074): a version of a page, its blocks as they were (without addresses for their files).</summary>
internal sealed record PageVersionResponse(int Number, string Title, IReadOnlyList<PageBlockResponse> Blocks);

/// <summary>EDT-12 (ADR 0074): the version a restore made, and the page's new row version.</summary>
internal sealed record PageRestoredResponse(int Number, string RowVersion);

/// <summary>
/// EDT-12 for pages (ADR 0074, amended): version <see cref="Number"/> compared with version <see cref="With"/> (or the
/// page now, when null), in the shape of a guide's comparison. Pages have no description, so it is always empty.
/// </summary>
internal sealed record PageVersionDiffResponse(
    int Number,
    int? With,
    bool Changed,
    IReadOnlyList<DiffSpan> Title,
    IReadOnlyList<DiffSpan> Description,
    IReadOnlyList<PageBlockDiffResponse> Rows);

/// <summary>
/// One block of a page comparison, in the newer order (blocks that went are where they were). <see cref="FileChanged"/>:
/// an image, video or file block holds another file; <see cref="ContentChanged"/>: it shows another guide or guide
/// version, another video, or a heading changed level. The image links go to an image block's picture as it was and as
/// it is, at <see cref="VersionEndpoints.CompareImageSize"/> pixels wide.
/// </summary>
internal sealed record PageBlockDiffResponse(
    Guid Id,
    RowChange Change,
    PageBlockKind Kind,
    IReadOnlyList<DiffSpan> Text,
    bool FormattingChanged,
    bool FileChanged,
    bool ContentChanged,
    string? BeforeImage,
    string? AfterImage,
    CalloutStyle? BeforeStyle,
    CalloutStyle? AfterStyle);

internal sealed record PageSavedResponse(string RowVersion, string Title)
{
    /// <summary>EDT-12 (ADR 0074): the page's status after the change.</summary>
    public GuideStatus Status { get; init; }
}

/// <summary>
/// A block; <c>videoUrl</c> is the address of a YouTube or Vimeo video on its site, and <c>fileUrl</c> the page's own
/// address of its image, video or file.
/// </summary>
internal sealed record PageBlockResponse(
    Guid Id,
    PageBlockKind Kind,
    string Html,
    string Text,
    int? Level,
    Guid? GuideId,
    int? GuideVersion,
    CalloutStyle? CalloutStyle,
    VideoProvider? VideoProvider,
    string? VideoId,
    string? VideoUrl,
    string? FileUrl,
    string? FileName,
    long? FileSize,
    int? Width,
    int? Height,
    string RowVersion);

internal sealed record PageResponse(
    Guid Id,
    Guid WorkspaceId,
    Guid FolderId,
    string Title,
    Guid OwnerId,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    string RowVersion,
    AccessLevel Permission,
    IReadOnlyList<PageBlockResponse> Blocks)
{
    /// <summary>LIB-04 (ADR 0074): the page's tags, by name.</summary>
    public IReadOnlyList<TagResponse> Tags { get; init; } = [];

    /// <summary>LIB-07 (ADR 0074): whether the page is one of the caller's favourites.</summary>
    public bool IsFavourite { get; init; }

    /// <summary>EDT-12 (ADR 0074): Draft, Published, InReview or Archived.</summary>
    public GuideStatus Status { get; init; }

    /// <summary>COL-04 (ADR 0074): in a folder that requires approvals, the version its readers get.</summary>
    public int? PublishedVersionNumber { get; init; }

    /// <summary>COL-04: the version these blocks are (readers in a folder that requires approvals); null for the page itself.</summary>
    public int? ShownVersionNumber { get; init; }
}

/// <summary>
/// The block a command changed (null for a removal or a new order), every block in order, and the page's new row
/// version (every change to a block touches the page).
/// </summary>
internal sealed record PageBlocksResponse(PageBlockResponse? Block, IReadOnlyList<PageBlockResponse> Blocks, string? PageRowVersion);

/// <summary>Who reads a pinned guide version's screenshot: the page as they read it, and who they are (null for nobody signed in).</summary>
internal sealed record PinnedImageReader(Nabu.Core.Pages.Page Page, bool SeesDraft, Guid? UserId);
