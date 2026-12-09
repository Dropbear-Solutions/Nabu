using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SHR-03, LIB-01 and IMG-08: stable image addresses for pages. A page cannot embed signed <c>/media</c> URLs for images
/// that load lazily, because those URLs expire after 15 minutes; these addresses check the guide permission on
/// every request (SEC-15), render the flattened image if it is missing or stale (PRV-02: blur is baked in, so the
/// original never reaches the page) and redirect to a freshly signed <c>/media</c> URL for the signed-in person.
/// </summary>
internal static class GuideImageEndpoints
{
    public static IEndpointRouteBuilder MapGuideImageEndpoints(this IEndpointRouteBuilder app)
    {
        var guide = app.MapGroup("/guides/{guideId:guid}").ExcludeFromDescription();
        guide.MapGet("/steps/{stepId:guid}/image", StepImageAsync)
            .RequireAuthorization(Policies.GuideView)
            .WithName("GuideStepImage");
        guide.MapGet("/steps/{stepId:guid}/editable", EditableAsync)
            .RequireAuthorization(Policies.GuideEdit)
            .WithName("GuideStepEditable");
        guide.MapGet("/steps/{stepId:guid}/original", OriginalAsync)
            .RequireAuthorization(Policies.GuideView)
            .WithName("GuideStepOriginal");
        guide.MapGet("/thumbnail", ThumbnailAsync)
            .RequireAuthorization(Policies.GuideView)
            .WithName("GuideThumbnail");
        guide.MapGet("/versions/{number:int}/rows/{rowId:guid}/image", VersionImageAsync)
            .RequireAuthorization(Policies.GuideEdit)
            .WithName("GuideVersionImage");
        return app;
    }

    /// <summary>
    /// EDT-12 (ADR 0057): the address of a screenshot as version <paramref name="number"/> showed it, for the guide's
    /// editors comparing versions: a rendition with every blur, crop and annotation of the time drawn in.
    /// </summary>
    public static string VersionImagePath(Guid guideId, int number, Guid rowId, int size = RenditionSizes.Full) =>
        WithSize(string.Create(CultureInfo.InvariantCulture, $"/guides/{guideId}/versions/{number}/rows/{rowId}/image"), size);

    /// <summary>The address of a step's image on a page, at one of <see cref="RenditionSizes"/> (NFR-04: <c>srcset</c>).</summary>
    public static string StepImagePath(Guid guideId, Guid stepId, int size = RenditionSizes.Full) =>
        WithSize($"/guides/{guideId}/steps/{stepId}/image", size);

    /// <summary>IMG-08 and PRV-07: the address of the image the editor draws on (editors only; blurs and redactions baked in).</summary>
    public static string StepEditablePath(Guid guideId, Guid stepId) => $"/guides/{guideId}/steps/{stepId}/editable";

    /// <summary>
    /// IMG-08 and PRV-07: the editor's image of a step at its stable address, which redirects to a freshly signed URL;
    /// the step's row version in the query makes the browser fetch it again after every change.
    /// </summary>
    public static StepImage? EditableImage(Guid guideId, Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step is { ImageBlobKey: not null, ImageWidth: { } width, ImageHeight: { } height }
            ? new StepImage($"{StepEditablePath(guideId, step.Id)}?v={Uri.EscapeDataString(Convert.ToBase64String(step.RowVersion))}", width, height, IsOriginal: true)
            : null;
    }

    /// <summary>PRV-07 (ADR 0043): the address of a step's stored screenshot, unredacted (the workspace's Owners and Admins only).</summary>
    public static string StepOriginalPath(Guid guideId, Guid stepId) => $"/guides/{guideId}/steps/{stepId}/original";

    /// <summary>The address of a guide's thumbnail on a page; a larger <paramref name="size"/> for high-density screens.</summary>
    public static string ThumbnailPath(Guid guideId, int size = RenditionSizes.Thumbnail) =>
        size == RenditionSizes.Thumbnail ? $"/guides/{guideId}/thumbnail" : WithSize($"/guides/{guideId}/thumbnail", size);

    /// <summary>Adds <c>?w=</c> for a scaled-down size; the full size needs none.</summary>
    internal static string WithSize(string path, int size) =>
        size == RenditionSizes.Full ? path : string.Create(CultureInfo.InvariantCulture, $"{path}?w={size}");

    /// <summary>A step's image as the person reads it (COL-04: readers of a guide that needs approvals get its published version's).</summary>
    private static async Task<Results<RedirectHttpResult, NotFound>> StepImageAsync(
        Guid stepId,
        int? w,
        HttpContext context,
        GuideReaders readers,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var step = await readers.StepAsync(access.Guide, stepId, access.CanEdit, cancellationToken);
        var image = step is null ? null : await media.RenditionAsync(step, RenditionSizes.Parse(w), MediaAudience.ForUser(access.UserId), cancellationToken);
        return Redirect(context, image);
    }

    /// <summary>IMG-08 and PRV-07: the image the editor draws the highlight and crop over, every blur and redaction baked in.</summary>
    private static async Task<Results<RedirectHttpResult, NotFound>> EditableAsync(
        Guid stepId,
        int? w,
        HttpContext context,
        NabuDbContext db,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var step = await db.Steps.AsNoTracking().SingleOrDefaultAsync(s => s.Id == stepId && s.GuideId == access.Guide.Id, cancellationToken);
        // GEN-07 (ADR 0074): ?w= asks for a smaller copy, for the srcset of the editor's step cards.
        var image = step is not null && access.CanEdit ? await media.EditableAsync(step, MediaAudience.ForUser(access.UserId), cancellationToken, w) : null;
        return Redirect(context, image);
    }

    /// <summary>
    /// PRV-07 (ADR 0043): the stored screenshot itself, without its blurs and redactions, for the workspace's Owners and
    /// Admins only (404 for anyone else, as if it did not exist). Every request is audited.
    /// </summary>
    private static async Task<Results<RedirectHttpResult, NotFound>> OriginalAsync(
        Guid stepId,
        HttpContext context,
        NabuDbContext db,
        GuideMediaService media,
        Nabu.Core.Events.IDomainEvents events,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        if (access.Role < Nabu.Core.Workspaces.WorkspaceRole.Admin)
        {
            return TypedResults.NotFound();
        }

        var step = await db.Steps.AsNoTracking().SingleOrDefaultAsync(s => s.Id == stepId && s.GuideId == access.Guide.Id, cancellationToken);
        var image = step is null ? null : media.Unredacted(step, access.UserId);
        if (image is not null)
        {
            await events.PublishAsync(
                new Nabu.Core.Events.StepOriginalViewed(access.Guide.Id, access.Guide.Title, stepId) { WorkspaceId = access.Guide.WorkspaceId, ActorUserId = access.UserId },
                cancellationToken);
        }

        return Redirect(context, image);
    }

    private static async Task<Results<RedirectHttpResult, NotFound>> ThumbnailAsync(
        int? w,
        HttpContext context,
        NabuDbContext db,
        GuideReaders readers,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var step = !access.CanEdit && await readers.PinnedAsync(access.Guide, cancellationToken)
            ? (await readers.PublishedAsync(access.Guide, cancellationToken))?.Rows.FirstOrDefault(s => s.ImageBlobKey is not null)
            : await db.Steps.AsNoTracking()
                .Where(s => s.GuideId == access.Guide.Id && s.ImageBlobKey != null)
                .OrderBy(s => s.SortOrder)
                .ThenBy(s => s.CreatedUtc)
                .FirstOrDefaultAsync(cancellationToken);
        var size = w is null ? RenditionSizes.Thumbnail : RenditionSizes.Parse(w);
        var image = step is null ? null : await media.RenditionAsync(step, size, MediaAudience.ForUser(access.UserId), cancellationToken);
        return Redirect(context, image);
    }

    /// <summary>
    /// EDT-12 (ADR 0057): a screenshot as a version showed it, rendered from the stored file if no rendition is left. A
    /// screenshot that blurs were flattened into since is never shown again (PRV-07), and one whose file has gone
    /// cannot be: both answer 404.
    /// </summary>
    private static async Task<Results<RedirectHttpResult, NotFound>> VersionImageAsync(
        int number,
        Guid rowId,
        int? w,
        HttpContext context,
        VersionService versions,
        GuideMediaService media,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        if (await versions.ImageAsync(access.Guide.Id, number, rowId, cancellationToken) is not { } shown)
        {
            return TypedResults.NotFound();
        }

        // The row as the version had it; never saved.
        var step = new Step { Id = rowId, GuideId = access.Guide.Id, ImageBlobKey = shown.Key, ImageWidth = shown.Width, ImageHeight = shown.Height, ViewJson = shown.ViewJson };
        var image = await media.RenditionAsync(step, RenditionSizes.Parse(w), MediaAudience.ForUser(access.UserId), cancellationToken);
        return Redirect(context, image);
    }

    private static Results<RedirectHttpResult, NotFound> Redirect(HttpContext context, StepImage? image)
    {
        if (image is null)
        {
            return TypedResults.NotFound();
        }

        // The redirect itself is never cached: access is checked again next time.
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Redirect(image.Url);
    }
}
