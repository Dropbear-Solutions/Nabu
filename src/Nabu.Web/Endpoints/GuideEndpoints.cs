using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Common;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Imports;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Media;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// LIB-01, EDT-04: guides. Every route with <c>{guideId}</c> is protected by a guide policy (SEC-15), which answers
/// 404 for a guide the caller cannot see. The IDOR test suite enumerates these routes, so a new one cannot be added
/// without an access test.
/// </summary>
internal static class GuideEndpoints
{
    public const int MaxPageSize = 100;

    public static RouteGroupBuilder MapGuideEndpoints(this RouteGroupBuilder api)
    {
        var guides = api.MapGroup("/guides").WithTags("Guides");
        guides.MapGet("/", ListAsync)
            .RequireAuthorization(Policies.LibraryReader)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListGuides")
            .WithSummary("Lists the guides in the current workspace that the caller can see. q searches titles, descriptions and step text (LIB-02). folder shows one folder (and everything below it when searching or filtering), favourites=true the caller's favourites; owner, domain, app (the desktop app a guide was recorded in, as sourceApp gives it), tag, status (active, draft, inreview, published, archived or all; active leaves out archived guides), from and to (when last updated: ISO 8601 times, from inclusive, to exclusive) filter (LIB-05); sort is newest (default), oldest, name, namedescending, created or createdoldest (LIB-06). site (GUI-01) is a host name or a web page's address: the guides with any step recorded on its host (it decides over a domain for the same host), and with an address, those with a step on that page first, marked onPage. A page at a time: page and pageSize, or cursor (NFR-03): the nextCursor of the answer before, with the same sort and filters, for the guides after it; nextCursor is null on the last page, and for sort=mostviewed or a site's address, which page through by number only. Guests get 404 (USR-07).");
        guides.MapPost("/", CreateAsync)
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("CreateGuide")
            .WithSummary("Creates an empty draft guide owned by the caller, in folderId if given (LIB-03), otherwise in their personal space.");
        guides.MapPost("/import", ImportAsync)
            .RequireAuthorization(Policies.WorkspaceEditor)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .RequireRateLimiting(Security.RateLimits.Upload)
            .WithMetadata(new RequestSizeLimitAttribute(MaxImportRequestBytes))
            .Accepts<IFormFile>("multipart/form-data")
            .WithName("ImportGuide")
            .WithSummary("EXP-10: makes a draft guide owned by the caller from a guide exported from Scribe (form part 'file': the PDF of Export to PDF, or the .docx of Export to Microsoft Word; at most 90 MB), in folderId if given (a form field), otherwise in their personal space. Each numbered step becomes a step with its screenshot, checked for sensitive text like a recorded one; the title and description come with it. Answers 201 with the guide's id, title, number of steps and how many screenshots could not be read (those steps have none), and its editor's address.");
        guides.MapGet("/{guideId:guid}", GetAsync)
            .RequireAuthorization(Policies.GuideView)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithMetadata(new HoneyTraps.OpensItemAttribute()) // SEC-20
            .WithName("GetGuide")
            .WithSummary("Returns a guide with its steps. Editors receive each full image (blurs and redactions already applied) and its layers; everyone else flattened images.");
        guides.MapPatch("/{guideId:guid}", UpdateAsync)
            .RequireAuthorization(Policies.GuideEdit)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("UpdateGuide")
            .WithSummary("Changes the title, description or status. Send the rowVersion you last received; 409 means someone else saved first. Answers with the new rowVersion and the fields as stored.");
        guides.MapDelete("/{guideId:guid}", DeleteAsync)
            .RequireAuthorization(Policies.GuideManage)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("DeleteGuide")
            .WithSummary("Moves the guide to the trash (LIB-08), from where it can be restored. Manage is needed. Answers 204; with Prefer: return=representation, 200 with the trash entry (trashEntryId), which POST /api/v1/trash/{entryId}/restore restores, as for pages and folders.");
        guides.MapPut("/{guideId:guid}/folder", MoveAsync)
            .RequireAuthorization(Policies.GuideManage)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("MoveGuide")
            .WithSummary("LIB-03: moves the guide into another folder. Manage on the guide and the right to add guides to the folder are needed.");

        // SEC-08 (ADR 0037): the signed /media addresses in guide reads open only with the sign-in cookie, so API clients
        // with a personal access token or an API key read images here.
        guides.MapGet("/{guideId:guid}/steps/{stepId:guid}/image", StepImageAsync)
            .RequireAuthorization(Policies.GuideView)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("GetStepImage")
            .WithSummary("The step's image as WebP, with blur, crop and highlight baked in (PRV-02), w pixels wide (400, 800, 1280 or 1920) or full size. For API clients: the image addresses in a guide open only in a signed-in browser.");
        return api;
    }

    private static async Task<Results<FileStreamHttpResult, NotFound>> StepImageAsync(
        Guid stepId,
        int? w,
        HttpContext context,
        GuideReaders readers,
        GuideMediaService media,
        Nabu.Core.Storage.IBlobStore blobs,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var step = await readers.StepAsync(access.Guide, stepId, access.CanEdit, cancellationToken);
        var rendition = step is null ? null : await media.EnsureRenditionAsync(step, Nabu.Core.Imaging.RenditionSizes.Parse(w), cancellationToken);
        var stream = rendition is null ? null : await blobs.OpenReadAsync(rendition.BlobKey, cancellationToken);
        if (stream is null)
        {
            return TypedResults.NotFound();
        }

        // Access is checked again on every request; nothing is kept by shared caches.
        context.Response.Headers.CacheControl = "private, no-store";
        return TypedResults.Stream(stream, Nabu.Core.Storage.BlobKeys.GetContentType(rendition!.BlobKey));
    }

    private static async Task<Results<Ok<GuideListResponse>, ValidationProblem, ForbidHttpResult>> ListAsync(
        CurrentWorkspace current,
        IStringLocalizer<SharedResource> l,
        GuideLibrary library,
        GuideMediaService media,
        string? q,
        string? sort,
        int? page,
        int? pageSize,
        Guid? folder,
        bool? favourites,
        Guid? owner,
        string? domain,
        Guid? tag,
        string? status,
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? site,
        string? cursor,
        string? app,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        GuideSite? guideSite = null;
        if (site is not null && !GuideSite.TryParse(site, out guideSite))
        {
            return Invalid(l["Site is a host name, such as app.example.com, or a web address that starts with http:// or https://."], "site");
        }

        if (!TryParseSort(sort, out var order))
        {
            return Invalid(l["Sort by newest, oldest, name, namedescending, created, createdoldest or mostviewed."], "sort");
        }

        if (!TryParseStatus(status, out var statusFilter))
        {
            return Invalid(l["Status is active, draft, inreview, published, archived or all."], "status");
        }

        if (!TryParseCursor(cursor, order, guideSite?.Page is null, l, out var after, out var cursorError))
        {
            return Invalid(cursorError, "cursor");
        }

        var query = new LibraryQuery(q, order, page ?? 1, Math.Clamp(pageSize ?? 50, 1, MaxPageSize), folder, favourites == true, owner, domain, tag, statusFilter, from?.UtcDateTime, to?.UtcDateTime, guideSite, after, string.IsNullOrEmpty(app) ? null : app);
        var result = await library.ListAsync(session.WorkspaceId, session.UserId, session.Role, query, cancellationToken);
        // COL-04: the guide's current first screenshot is not for readers of a published version.
        var thumbnails = await media.ExistingThumbnailsAsync([.. result.Items.Where(i => !i.ReadsPublishedVersion).Select(i => i.Id)], MediaAudience.ForUser(session.UserId), cancellationToken);
        var items = result.Items.Select(i => new GuideSummaryResponse(
                i.Id,
                i.Title,
                i.Status,
                i.SourceDomain,
                new PersonResponse(i.OwnerId, i.OwnerName),
                i.StepCount,
                i.UpdatedUtc,
                i.Permission,
                thumbnails.TryGetValue(i.Id, out var thumbnail) ? StepImageResponse.From(thumbnail) : null,
                i.CreatedUtc,
                i.FolderId,
                i.IsFavourite,
                [.. (i.Tags ?? []).Select(TagResponse.From)],
                i.OnPage,
                i.SourceApp))
            .ToList();
        return TypedResults.Ok(new GuideListResponse(items, result.Total, result.Page, result.PageSize, result.Search, result.Next?.Encode()));
    }

    /// <summary>
    /// NFR-03 (ADR 0080): a list's <c>cursor</c>, the <c>nextCursor</c> of an earlier answer in the same order. None is
    /// fine; one from another order, or for an order that pages by number only, is refused.
    /// </summary>
    internal static bool TryParseCursor(string? cursor, LibrarySort sort, bool ordered, IStringLocalizer l, out LibraryCursor? after, out string error)
    {
        (after, error) = (null, string.Empty);
        if (string.IsNullOrEmpty(cursor))
        {
            return true;
        }

        if (!ordered || !LibraryCursor.Supports(sort))
        {
            error = l["This order has no cursor: use page."];
            return false;
        }

        if (!LibraryCursor.TryParse(cursor, sort, out var parsed))
        {
            error = l["Use the nextCursor of an earlier answer with the same sort, or leave cursor out."];
            return false;
        }

        after = parsed;
        return true;
    }

    /// <summary>LIB-05: <c>active</c> (or nothing) leaves out archived guides.</summary>
    internal static bool TryParseStatus(string? value, out StatusFilter status)
    {
        status = StatusFilter.Active;
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        return !value.All(char.IsDigit) && Enum.TryParse(value, ignoreCase: true, out status) && Enum.IsDefined(status);
    }

    internal static bool TryParseSort(string? value, out LibrarySort sort)
    {
        sort = LibrarySort.Newest;
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        return !value.All(char.IsDigit) && Enum.TryParse(value, ignoreCase: true, out sort) && Enum.IsDefined(sort);
    }

    /// <summary>EXP-10: the file part of an import, the folder field, and the largest request (the file and the form around it).</summary>
    public const string ImportFilePart = "file";

    public const string ImportFolderPart = "folderId";

    public const long MaxImportRequestBytes = GuideImportService.MaxFileBytes + (1024 * 1024);

    /// <summary>EXP-10 (ADR 0090): a guide from a Scribe export, as a PDF or a Word document.</summary>
    private static async Task<Results<Created<ImportedGuideResponse>, ValidationProblem, ForbidHttpResult>> ImportAsync(
        HttpContext context,
        CurrentWorkspace current,
        GuideImportService imports,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (!context.Request.HasFormContentType)
        {
            return Invalid(l["Send the file as multipart/form-data, in the part named file."], ImportFilePart);
        }

        var form = await context.Request.ReadFormAsync(new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = MaxImportRequestBytes }, cancellationToken);
        if (form.Files.GetFile(ImportFilePart) is not { Length: > 0 } file)
        {
            return Invalid(l["Choose a PDF or Word file exported from Scribe."], ImportFilePart);
        }

        Guid? folderId = null;
        if (!string.IsNullOrWhiteSpace(form[ImportFolderPart]))
        {
            if (!Guid.TryParse(form[ImportFolderPart], out var folder))
            {
                return Invalid(l["You cannot add guides to this folder."], ImportFolderPart);
            }

            folderId = folder;
        }

        await using var stream = file.OpenReadStream();
        var result = await imports.ImportAsync(session.WorkspaceId, session.UserId, session.Role, stream, file.FileName, folderId, cancellationToken);
        if (!result.Succeeded)
        {
            return Invalid(result.Error!, ImportFilePart);
        }

        var imported = result.Value!;
        return TypedResults.Created(
            $"/api/v1/guides/{imported.GuideId}",
            new ImportedGuideResponse(imported.GuideId, imported.Title, imported.Steps, imported.ScreenshotsNotImported, $"/guides/{imported.GuideId}/edit"));
    }

    private static async Task<Results<Created<GuideResponse>, ValidationProblem, ForbidHttpResult>> CreateAsync(
        CreateGuideRequest request,
        CurrentWorkspace current,
        GuideService guides,
        IPermissionService permissions,
        GuideMediaService media,
        NabuDbContext db,
        GuideReaders readers,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var result = await guides.CreateAsync(session.WorkspaceId, session.UserId, session.Role, request.Title, request.DescriptionHtml, cancellationToken, request.FolderId);
        if (!result.Succeeded)
        {
            return Invalid(result.Error!);
        }

        var created = await permissions.FindGuideAsync(result.Value!.Id, session.UserId, cancellationToken)
            ?? throw new InvalidOperationException("A guide that was just created could not be loaded.");
        var body = await ToResponseAsync(created, (await readers.ReadAsync(created.Guide, seesDraft: true, cancellationToken))!, media, db, cancellationToken);
        return TypedResults.Created($"/api/v1/guides/{body.Id}", body);
    }

    /// <summary>
    /// The guide as the caller reads it (COL-04): people who can edit it get the guide itself; in a folder that requires
    /// approvals, everyone else gets the version published for readers, and 404 while none has been.
    /// </summary>
    private static async Task<Results<Ok<GuideResponse>, NotFound>> GetAsync(HttpContext context, GuideMediaService media, NabuDbContext db, GuideReaders readers, CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var readable = await readers.ReadAsync(access.Guide, access.CanEdit, cancellationToken);
        return readable is null ? TypedResults.NotFound() : TypedResults.Ok(await ToResponseAsync(access, readable, media, db, cancellationToken));
    }

    private static async Task<Results<Ok<GuideSavedResponse>, ValidationProblem, Conflict<ProblemDetails>>> UpdateAsync(
        UpdateGuideRequest request,
        HttpContext context,
        GuideService guides,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!TryDecodeRowVersion(request.RowVersion, out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the guide you are changing."], "rowVersion");
        }

        var access = context.GetGuideAccess();
        var result = await guides.UpdateAsync(access, new GuideChanges(request.Title, request.DescriptionHtml, request.Status, request.Language), rowVersion, cancellationToken);
        return result.Status switch
        {
            ChangeStatus.Saved => TypedResults.Ok(new GuideSavedResponse(
                Convert.ToBase64String(result.RowVersion!),
                access.Guide.UpdatedUtc,
                access.Guide.Title,
                access.Guide.DescriptionHtml,
                access.Guide.Status,
                access.Guide.Language)),
            ChangeStatus.Conflict => TypedResults.Conflict(ConflictProblem(l)),
            _ => Invalid(result.Error!),
        };
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem>> MoveAsync(MoveGuideRequest request, HttpContext context, FolderCommands folders, CancellationToken cancellationToken)
    {
        var result = await folders.MoveGuideAsync(context.GetGuideAccess(), request.FolderId, cancellationToken);
        return result.Outcome switch
        {
            LibraryOutcome.Done => TypedResults.NoContent(),
            LibraryOutcome.NotFound => TypedResults.NotFound(),
            _ => Invalid(result.Error!, "folderId"),
        };
    }

    /// <summary>LIB-08: moves the guide to the trash, from where it can be restored until its retention ends.</summary>
    private static async Task<Results<NoContent, Ok<TrashedResponse>, ValidationProblem>> DeleteAsync(HttpContext context, TrashService trash, CancellationToken cancellationToken)
    {
        var result = await trash.DeleteGuideAsync(context.GetGuideAccess(), cancellationToken);
        if (!result.Succeeded)
        {
            return Invalid(result.Error!);
        }

        // LIB-08 (ADR 0084): 204 as version 1 always answered; the trash entry, as for pages and folders, when asked for.
        return result.Value is { } entry && TrashEndpoints.PrefersRepresentation(context)
            ? TypedResults.Ok(new TrashedResponse(entry))
            : TypedResults.NoContent();
    }

    private static async Task<GuideResponse> ToResponseAsync(GuideAccess access, ReadableGuide readable, GuideMediaService media, NabuDbContext db, CancellationToken cancellationToken)
    {
        var guide = access.Guide;
        var steps = readable.Rows;
        var ownerName = await db.Users.Where(u => u.Id == guide.OwnerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        var audience = MediaAudience.ForUser(access.UserId);
        var numbers = StepNumbers.Of(steps.Select(s => s.Kind));
        var stepResponses = new List<StepResponse>(steps.Count);
        foreach (var (step, index) in steps.Select((s, i) => (s, i)))
        {
            // PRV-02 and PRV-07: editors receive the full image (blurs and redactions baked in) with its layers; everyone
            // else the flattened image.
            var image = access.CanEdit ? await media.EditableAsync(step, audience, cancellationToken) : await media.FlattenedAsync(step, audience, cancellationToken);
            stepResponses.Add(ToStepResponse(step, numbers[index], image, access.CanEdit));
        }

        return new GuideResponse(
            guide.Id,
            guide.WorkspaceId,
            readable.Title,
            readable.DescriptionHtml,
            guide.SourceDomain,
            guide.Status,
            guide.Language,
            new PersonResponse(guide.OwnerId, ownerName),
            guide.CreatedUtc,
            readable.UpdatedUtc,
            Convert.ToBase64String(guide.RowVersion),
            access.Level,
            stepResponses,
            guide.SourceApp);
    }

    /// <summary>
    /// A step as the API returns it. <paramref name="canEdit"/> adds the layers of the original image (IMG-08) and where
    /// a copied row came from (EDT-11). A section
    /// heading (GEN-06) and a callout (EDT-07, with its <c>calloutStyle</c>) have no number, image or layers.
    /// </summary>
    internal static StepResponse ToStepResponse(Step step, int? number, StepImage? image, bool canEdit) => new(
        step.Id,
        number,
        step.Kind,
        step.CalloutStyle,
        step.ActionType,
        step.InstructionHtml,
        step.PageUrl,
        step.PageTitle,
        step.TypedValue,
        step.NeedsReview,
        StepTarget.FrameNotReached(step.TargetJson),
        image is null ? null : StepImageResponse.From(image),
        canEdit && step.ImageBlobKey is not null ? StepView.Parse(step.ViewJson) : null,
        canEdit ? step.FlattenDueUtc : null,
        Convert.ToBase64String(step.RowVersion))
    {
        CopiedFrom = canEdit ? StepSource.Of(step) : null,
    };

    internal static bool TryDecodeRowVersion(string? value, out byte[] rowVersion)
    {
        rowVersion = [];
        if (string.IsNullOrEmpty(value) || value.Length > 24)
        {
            return false;
        }

        var buffer = new byte[16];
        if (!Convert.TryFromBase64String(value, buffer, out var written) || written != 8)
        {
            return false;
        }

        rowVersion = buffer[..written];
        return true;
    }

    internal static ProblemDetails ConflictProblem(IStringLocalizer l) => new()
    {
        Status = StatusCodes.Status409Conflict,
        Title = l["Someone else changed this in the meantime."],
        Detail = l["Reload to see their changes, then make yours again."],
    };

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

internal sealed record PersonResponse(Guid Id, string DisplayName);

internal sealed record StepImageResponse(string Url, int Width, int Height, bool Original)
{
    public static StepImageResponse From(StepImage image) => new(image.Url, image.Width, image.Height, image.IsOriginal);
}

internal sealed record GuideSummaryResponse(
    Guid Id,
    string Title,
    GuideStatus Status,
    string? SourceDomain,
    PersonResponse Owner,
    int StepCount,
    DateTime UpdatedUtc,
    AccessLevel Permission,
    StepImageResponse? Thumbnail,
    DateTime CreatedUtc,
    Guid FolderId,
    bool Favourite,
    IReadOnlyList<TagResponse> Tags,
    bool OnPage,
    string? SourceApp = null);

/// <summary>
/// A page of the library. NFR-03 (ADR 0080): <see cref="NextCursor"/> asks for the next page (<c>cursor</c>); null on
/// the last page and for orders without cursors. <see cref="Page"/> is 0 for a page asked for by its cursor.
/// </summary>
internal sealed record GuideListResponse(IReadOnlyList<GuideSummaryResponse> Items, int Total, int Page, int PageSize, string Search, string? NextCursor = null);

/// <summary>
/// A row of a guide. <see cref="Kind"/> (GEN-06, ADR 0033) is <c>Step</c> or <c>Section</c>, a heading whose title is
/// <see cref="InstructionHtml"/>; clients that do not know a kind should show its text without a number. Only steps
/// have a <see cref="Number"/>: 1, 2, 3 and on, straight through the sections. <see cref="FrameNotReached"/> (CAP-14,
/// ADR 0076): the step was recorded as a click into a frame the extension could not get into.
/// </summary>
internal sealed record StepResponse(
    Guid Id,
    int? Number,
    StepKind Kind,
    CalloutStyle? CalloutStyle,
    StepActionType ActionType,
    string InstructionHtml,
    string? PageUrl,
    string? PageTitle,
    string? TypedValue,
    bool NeedsReview,
    bool FrameNotReached,
    StepImageResponse? Image,
    StepView? View,
    DateTime? ReviewDueUtc,
    string RowVersion)
{
    /// <summary>
    /// EDT-11 (ADR 0077): for people who can edit the guide, the guide and row this one was copied from (null for
    /// everyone else, and for a row that was not copied). Only ids: show the source's title only to people who can read
    /// it, as the editor does.
    /// </summary>
    public StepSource? CopiedFrom { get; init; }
}

internal sealed record GuideResponse(
    Guid Id,
    Guid WorkspaceId,
    string Title,
    string DescriptionHtml,
    string? SourceDomain,
    GuideStatus Status,
    string Language,
    PersonResponse Owner,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    string RowVersion,
    AccessLevel Permission,
    IReadOnlyList<StepResponse> Steps,
    string? SourceApp = null);

/// <summary>The guide's new row version and its fields as stored (title tidied, description sanitised).</summary>
internal sealed record GuideSavedResponse(string RowVersion, DateTime UpdatedUtc, string Title, string DescriptionHtml, GuideStatus Status, string Language);

internal sealed record CreateGuideRequest(string? Title, string? DescriptionHtml, Guid? FolderId = null);

/// <summary>
/// EXP-10: the guide an import made. <paramref name="ScreenshotsNotImported"/> counts the screenshots that could not be
/// read (their steps have none); <paramref name="EditorPath"/> opens the guide in the editor, on this server.
/// </summary>
internal sealed record ImportedGuideResponse(Guid Id, string Title, int StepCount, int ScreenshotsNotImported, string EditorPath);

/// <param name="Language">L10N-03: the guide's language as a culture name, such as <c>fr</c> or <c>pt-BR</c>.</param>
internal sealed record UpdateGuideRequest(string? RowVersion, string? Title, string? DescriptionHtml, GuideStatus? Status, string? Language = null);
