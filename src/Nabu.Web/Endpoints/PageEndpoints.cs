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
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// PAG-01 to PAG-05 (ADR 0059): pages and their blocks. Every route with a <c>{pageId}</c> checks the caller's level on
/// the page (404 for a page they cannot see, 403 for one they can only read). Files of a page are served from the
/// page's own addresses, which check access on every request.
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
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListPages")
            .WithSummary("The pages of the current workspace the caller can see (at most 100), newest change first; only those in folder when given, and those whose titles hold every word of q (then anywhere below folder).");
        pages.MapGet("/templates", Templates)
            .RequireAuthorization(Policies.WorkspaceMember)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListPageTemplates")
            .WithSummary("The templates a page can start from (PAG-05), in the caller's language.");
        pages.MapPost("/", CreateAsync)
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("CreatePage")
            .WithSummary("Makes a page in folderId (the caller's own space when null) from template (blank by default).");
        pages.MapGet("/{pageId:guid}", GetAsync)
            .RequireAuthorization(Policies.PageView)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("GetPage")
            .WithSummary("A page with its blocks in order. A guide block names its guide; the guide itself is read through the guide API, as the caller may read it.");
        pages.MapPatch("/{pageId:guid}", RenameAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("RenamePage")
            .WithSummary("Renames a page. Send its rowVersion; 409 means someone else saved first.");
        pages.MapDelete("/{pageId:guid}", DeleteAsync)
            .RequireAuthorization(Policies.PageManage)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("DeletePage")
            .WithSummary("Moves a page to the trash. Answers with the trash entry, which restores it.");
        pages.MapPost("/{pageId:guid}/blocks", AddBlockAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("AddPageBlock")
            .WithSummary("Adds a block after afterBlockId (first when null): Heading (text, level 2 or 3), Text (html), Callout (html, calloutStyle Tip, Note, Warning or Danger), Divider, Guide (guideId), Video (videoUrl of YouTube or Vimeo, or upload an MP4 next), Image or File (upload next).");
        pages.MapPut("/{pageId:guid}/blocks/order", ReorderAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("ReorderPageBlocks")
            .WithSummary("Puts the blocks in the order of blockIds, which must list every block once.");
        pages.MapPatch("/{pageId:guid}/blocks/{blockId:guid}", UpdateBlockAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("UpdatePageBlock")
            .WithSummary("Changes a block: a heading's text and level, a text's html, a callout's html and calloutStyle, a guide block's guideId, a video's videoUrl, a caption or alternative text (text). Send its rowVersion.");
        pages.MapDelete("/{pageId:guid}/blocks/{blockId:guid}", DeleteBlockAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("DeletePageBlock")
            .WithSummary("Removes a block (query rowVersion required).");
        pages.MapPost("/{pageId:guid}/blocks/{blockId:guid}/file", UploadAsync)
            .RequireAuthorization(Policies.PageEdit)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .RequireRateLimiting(Security.RateLimits.Upload)
            .Accepts<IFormFile>("multipart/form-data")
            .WithName("UploadPageBlockFile")
            .WithSummary("The file of an image (PNG, JPEG or WebP), file or video (MP4) block: form part 'file' and form field 'rowVersion'.");
        return api;
    }

    /// <summary>PAG-02: the page's own addresses of its files, for the browser (each checks the page permission).</summary>
    public static IEndpointRouteBuilder MapPageFileEndpoints(this IEndpointRouteBuilder app)
    {
        var page = app.MapGroup("/pages/{pageId:guid}/blocks/{blockId:guid}").ExcludeFromDescription().RequireAuthorization(Policies.PageView);
        page.MapGet("/image", (Guid blockId, HttpContext context, NabuDbContext db, IBlobStore blobs, CancellationToken cancellationToken) =>
            ServeAsync(blockId, PageBlockKind.Image, context, db, blobs, cancellationToken));
        page.MapGet("/video", (Guid blockId, HttpContext context, NabuDbContext db, IBlobStore blobs, CancellationToken cancellationToken) =>
            ServeAsync(blockId, PageBlockKind.Video, context, db, blobs, cancellationToken));
        page.MapGet("/file", (Guid blockId, HttpContext context, NabuDbContext db, IBlobStore blobs, CancellationToken cancellationToken) =>
            ServeAsync(blockId, PageBlockKind.File, context, db, blobs, cancellationToken));
        return app;
    }

    /// <summary>The address of a block's file on its page; the row version makes the browser fetch it again after a change.</summary>
    public static string? FileUrl(Guid pageId, PageBlock block)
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
            : $"/pages/{pageId}/blocks/{block.Id}/{part}?v={Uri.EscapeDataString(Convert.ToBase64String(block.RowVersion))}";
    }

    /// <summary>
    /// Streams a block's file. Images and videos are shown inline; any other file only ever downloads (with its name),
    /// and nothing is sniffed (PAG-02). Videos answer range requests, so players can seek.
    /// </summary>
    private static async Task<IResult> ServeAsync(Guid blockId, PageBlockKind kind, HttpContext context, NabuDbContext db, IBlobStore blobs, CancellationToken cancellationToken)
    {
        var access = context.GetPageAccess();
        var block = await db.PageBlocks.AsNoTracking().SingleOrDefaultAsync(b => b.Id == blockId && b.PageId == access.Page.Id && b.Kind == kind, cancellationToken);
        if (block?.FileKey is not { } key || await blobs.OpenReadAsync(key, cancellationToken) is not { } stream)
        {
            return Results.NotFound();
        }

        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return kind switch
        {
            PageBlockKind.File => Results.Stream(stream, "application/octet-stream", block.FileName ?? "file", enableRangeProcessing: stream.CanSeek),
            PageBlockKind.Video => Results.Stream(stream, "video/mp4", enableRangeProcessing: stream.CanSeek),
            _ => Results.Stream(stream, "image/webp"),
        };
    }

    private static async Task<Results<Ok<IReadOnlyList<PageSummaryResponse>>, ForbidHttpResult>> ListAsync(
        Guid? folder,
        string? q,
        CurrentWorkspace current,
        PageService pages,
        IPermissionService permissions,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var rows = await pages.ListAsync(session.WorkspaceId, session.UserId, session.Role, new LibraryQuery(Search: q, FolderId: folder), cancellationToken);
        var result = new List<PageSummaryResponse>(rows.Count);
        foreach (var row in rows)
        {
            var level = await permissions.GetLevelAsync(session.UserId, ItemRef.Page(row.Id), cancellationToken);
            result.Add(new PageSummaryResponse(row.Id, row.Title, row.FolderId, new PersonResponse(row.OwnerId, row.OwnerName), row.UpdatedUtc, level));
        }

        return TypedResults.Ok<IReadOnlyList<PageSummaryResponse>>(result);
    }

    private static Ok<IReadOnlyList<PageTemplateResponse>> Templates(IStringLocalizer<SharedResource> l) =>
        TypedResults.Ok<IReadOnlyList<PageTemplateResponse>>([.. PageTemplates.All(l).Select(t => new PageTemplateResponse(t.Key, t.Name, t.Description))]);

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

    private static async Task<Ok<PageResponse>> GetAsync(HttpContext context, PageService pages, CancellationToken cancellationToken) =>
        TypedResults.Ok(await ToResponseAsync(context.GetPageAccess(), pages, cancellationToken));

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
        var result = await pages.RenameAsync(access, request.Title, rowVersion, cancellationToken);
        return result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Ok(new PageSavedResponse(Convert.ToBase64String(result.PageRowVersion!), access.Page.Title)),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!, "title"),
        };
    }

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
        var result = await pages.AddBlockAsync(access, new NewBlock(request.AfterBlockId, kind, request.Html, request.Text, request.Level, request.GuideId, request.VideoUrl, request.CalloutStyle), cancellationToken);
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
        var result = await pages.UpdateBlockAsync(access, blockId, rowVersion, new BlockChanges(request.Html, request.Text, request.Level, request.GuideId, request.VideoUrl, request.CalloutStyle), cancellationToken);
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

    private static async Task<PageResponse> ToResponseAsync(PageAccess access, PageService pages, CancellationToken cancellationToken)
    {
        var page = access.Page;
        var blocks = await pages.BlocksAsync(page.Id, cancellationToken);
        return new PageResponse(
            page.Id,
            page.WorkspaceId,
            page.FolderId,
            page.Title,
            page.OwnerId,
            page.CreatedUtc,
            page.UpdatedUtc,
            Convert.ToBase64String(page.RowVersion),
            access.Level,
            [.. blocks.Select(b => ToBlockResponse(page.Id, b))]);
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

internal sealed record RenamePageRequest(string? RowVersion, string? Title);

/// <summary>PAG-01: <c>kind</c> is Heading, Text, Callout, Divider, Guide, Video, Image or File.</summary>
internal sealed record AddPageBlockRequest(Guid? AfterBlockId, PageBlockKind? Kind, string? Html, string? Text, int? Level, Guid? GuideId, string? VideoUrl, CalloutStyle? CalloutStyle = null);

internal sealed record UpdatePageBlockRequest(string? RowVersion, string? Html, string? Text, int? Level, Guid? GuideId, string? VideoUrl, CalloutStyle? CalloutStyle = null);

internal sealed record ReorderPageBlocksRequest(IReadOnlyList<Guid>? BlockIds);

internal sealed record PageSummaryResponse(Guid Id, string Title, Guid FolderId, PersonResponse Owner, DateTime UpdatedUtc, AccessLevel Permission);

internal sealed record PageTemplateResponse(string Key, string Name, string Description);

internal sealed record PageSavedResponse(string RowVersion, string Title);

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
    IReadOnlyList<PageBlockResponse> Blocks);

/// <summary>
/// The block a command changed (null for a removal or a new order), every block in order, and the page's new row
/// version (every change to a block touches the page).
/// </summary>
internal sealed record PageBlocksResponse(PageBlockResponse? Block, IReadOnlyList<PageBlockResponse> Blocks, string? PageRowVersion);
