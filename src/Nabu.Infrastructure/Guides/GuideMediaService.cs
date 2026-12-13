using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Guides;

/// <summary>A step image as a client receives it.</summary>
public sealed record StepImage(string Url, int Width, int Height, bool IsOriginal);

/// <summary>
/// PRV-07: a screenshot with what was blurred drawn in (<see cref="Baked"/>, a file of its own), or the same file when
/// nothing was; <see cref="ViewJson"/> holds the layers left: highlight, crop and annotations.
/// </summary>
public sealed record BakedImage(string Key, int Width, int Height, string? ViewJson, bool Baked);

/// <summary>
/// IMG-08, PRV-02, GEN-07 and NFR-04: step images. Readers get a flattened rendition at one of
/// <see cref="RenditionSizes"/>, made on demand (or ahead of time by <c>RenderStepImagesJob</c>) and cached until the
/// image or its layers change. PRV-07 (ADR 0043): editors get the <see cref="RenditionSizes.Editor"/> rendition, with
/// every blur and redaction baked in, and draw the crop and highlight over it; only a workspace's Owners and Admins can
/// get the screenshot itself. Renditions are stored by what they show, so copies of a step share them (ADR 0028).
/// Every URL names the guide it is shown in (ADR 0027).
/// </summary>
public sealed class GuideMediaService(
    NabuDbContext db,
    IBlobStore blobs,
    IStepImageRenderer renderer,
    MediaUrlSigner signer,
    TimeProvider time,
    ILogger<GuideMediaService> logger)
{
    /// <summary>
    /// PRV-07 (ADR 0043): the screenshot without its blurs and redactions: the original kept when they were flattened,
    /// or the stored image while they have not been. Null when the workspace kept no original. Only call this for the
    /// workspace's Owners and Admins; the media endpoint checks the role again for every request.
    /// </summary>
    public StepImage? Unredacted(Step step, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(step);
        var key = step.OriginalBlobKey ?? (step.ImageFlattenedUtc is null ? step.ImageBlobKey : null);
        return step is { ImageWidth: { } width, ImageHeight: { } height } && key is not null
            ? new StepImage(signer.CreateUrl(key, MediaAudience.ForUser(userId), MediaContext.ForGuide(step.GuideId)), width, height, IsOriginal: true)
            : null;
    }

    /// <summary>PRV-07: whether the step has an unredacted screenshot an Owner or Admin can open (see <see cref="Unredacted"/>).</summary>
    public static bool HasUnredacted(Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.OriginalBlobKey is not null || (step.ImageFlattenedUtc is null && step.ImageBlobKey is not null);
    }

    /// <summary>
    /// IMG-08 and PRV-07: the image editors draw the highlight and crop over: full size, every blur and redaction baked
    /// in. <see cref="StepImage.IsOriginal"/> is true: the layers' coordinates are in its pixels.
    /// </summary>
    /// <remarks>GEN-07 (ADR 0074): <paramref name="width"/> asks for a smaller copy, for the editor's step cards.</remarks>
    public async Task<StepImage?> EditableAsync(Step step, MediaAudience audience, CancellationToken cancellationToken, int? width = null)
    {
        var size = width is > 0 ? RenditionSizes.EditorAt(RenditionSizes.Parse(width)) : RenditionSizes.Editor;
        var rendition = await EnsureRenditionAsync(step, size, cancellationToken);
        return rendition is null ? null : ToImage(step.GuideId, rendition, audience) with { IsOriginal = rendition.Size == RenditionSizes.Editor };
    }

    /// <summary>The full-size flattened image (blur, crop and highlight baked in) for <paramref name="audience"/>.</summary>
    public Task<StepImage?> FlattenedAsync(Step step, MediaAudience audience, CancellationToken cancellationToken) =>
        RenditionAsync(step, RenditionSizes.Full, audience, cancellationToken);

    /// <summary>GEN-07: the small flattened image of a step for <paramref name="audience"/>, rendered first if needed.</summary>
    public Task<StepImage?> ThumbnailAsync(Step step, MediaAudience audience, CancellationToken cancellationToken) =>
        RenditionAsync(step, RenditionSizes.Thumbnail, audience, cancellationToken);

    /// <summary>The flattened image at <paramref name="size"/> (or the full image, if it is not wider), rendered first if needed.</summary>
    public async Task<StepImage?> RenditionAsync(Step step, int size, MediaAudience audience, CancellationToken cancellationToken)
    {
        var rendition = await EnsureRenditionAsync(step, size, cancellationToken);
        return rendition is null ? null : ToImage(step.GuideId, rendition, audience);
    }

    /// <summary>
    /// NFR-04: the renditions of <paramref name="steps"/> that already exist and are current, by step and size, so a
    /// page can link to them directly. Never renders; a missing size is left to the image endpoint, which renders it.
    /// </summary>
    public async Task<Dictionary<(Guid StepId, int Size), StepImage>> ExistingAsync(IReadOnlyCollection<Step> steps, MediaAudience audience, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var result = new Dictionary<(Guid, int), StepImage>();
        var ids = steps.Where(s => s.ImageBlobKey is not null).Select(s => s.Id).Distinct().ToList();
        foreach (var chunk in ids.Chunk(500))
        {
            var rows = await (from s in db.Steps.AsNoTracking()
                              join r in db.ImageRenditions.AsNoTracking() on s.ImageSourceHash equals r.SourceHash
                              where chunk.Contains(s.Id) && r.RendererVersion == renderer.Version
                              select new { s.Id, s.GuideId, Rendition = r })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                result[(row.Id, row.Rendition.Size)] = ToImage(row.GuideId, row.Rendition, audience);
            }
        }

        return result;
    }

    /// <summary>
    /// LIB-01: the thumbnail of each guide's first step with an image, where one is already rendered and current.
    /// Lists never render: the library asks the thumbnail endpoint for the others, which renders them (GEN-07).
    /// </summary>
    public async Task<Dictionary<Guid, StepImage>> ExistingThumbnailsAsync(IReadOnlyCollection<Guid> guideIds, MediaAudience audience, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guideIds);
        if (guideIds.Count == 0)
        {
            return [];
        }

        var firstSteps = await db.Steps.AsNoTracking()
            .Where(s => guideIds.Contains(s.GuideId)
                && s.ImageBlobKey != null
                && s.SortOrder == db.Steps.Where(o => o.GuideId == s.GuideId && o.ImageBlobKey != null).Min(o => (int?)o.SortOrder))
            .ToListAsync(cancellationToken);
        var existing = await ExistingAsync(firstSteps, audience, cancellationToken);
        var thumbnails = new Dictionary<Guid, StepImage>();
        foreach (var step in firstSteps)
        {
            var size = RenditionSizes.Effective(RenditionSizes.Thumbnail, RenderedWidth(step));
            if (existing.TryGetValue((step.Id, size), out var image))
            {
                thumbnails.TryAdd(step.GuideId, image);
            }
        }

        return thumbnails;
    }

    /// <summary>
    /// Returns the current rendition of a step image at <paramref name="size"/>, rendering and storing it first if
    /// needed. A size the image is not wider than returns the full-size rendition.
    /// </summary>
    public async Task<ImageRendition?> EnsureRenditionAsync(Step step, int size, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.ImageBlobKey is null)
        {
            return null;
        }

        // The editors' image is never cropped: its smaller copies are measured against the image's own width.
        size = RenditionSizes.Effective(size, RenditionSizes.IsEditor(size) ? step.ImageWidth ?? 0 : RenderedWidth(step));
        var hash = ImageSource.Hash(step.ImageBlobKey, step.ViewJson);
        var version = renderer.Version;
        var existing = await FindAsync(hash, version, size, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        await using var original = await blobs.OpenReadAsync(step.ImageBlobKey, cancellationToken);
        if (original is null)
        {
            logger.LogWarning("The original image of step {StepId} is missing from the blob store.", step.Id);
            return null;
        }

        var view = StepView.Parse(step.ViewJson);
        var image = await renderer.RenderAsync(original, RenditionSizes.IsEditor(size) ? view.ToEditorBase() : view, RenditionSizes.Options(size), cancellationToken);

        // A new key for every render: if another request renders the same image at the same time, the loser deletes its
        // own file and nobody else's.
        var key = $"{ImageRendition.Folder}/{Guid.NewGuid():N}.webp";
        using (var content = new MemoryStream(image.Data, writable: false))
        {
            await blobs.PutAsync(key, content, cancellationToken);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO [ImageRenditions] ([SourceHash], [RendererVersion], [Size], [BlobKey], [Width], [Height], [CreatedUtc], [OrphanedUtc])
            SELECT {hash}, {version}, {size}, {key}, {image.Width}, {image.Height}, {now}, NULL
            WHERE NOT EXISTS (SELECT 1 FROM [ImageRenditions] WITH (UPDLOCK, HOLDLOCK) WHERE [SourceHash] = {hash} AND [RendererVersion] = {version} AND [Size] = {size})
            """,
            cancellationToken);
        if (inserted > 0)
        {
            return new ImageRendition
            {
                SourceHash = hash,
                RendererVersion = version,
                Size = size,
                BlobKey = key,
                Width = image.Width,
                Height = image.Height,
                CreatedUtc = now,
            };
        }

        await blobs.DeleteAsync(key, cancellationToken);
        return await FindAsync(hash, version, size, cancellationToken);
    }

    /// <summary>
    /// GEN-07 (ADR 0074): the rendition of a page's image block at <paramref name="size"/>, made as a step's is: the
    /// image has no layers, so its renditions are only smaller. Null for a block without an image.
    /// </summary>
    public Task<ImageRendition?> EnsureRenditionAsync(Nabu.Core.Pages.PageBlock block, int size, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(block);
        return block is { Kind: Nabu.Core.Pages.PageBlockKind.Image, FileKey: { } key, Width: { } width, Height: { } height }
            ? EnsureRenditionAsync(new Step { Id = block.Id, ImageBlobKey = key, ImageWidth = width, ImageHeight = height }, size, cancellationToken)
            : Task.FromResult<ImageRendition?>(null);
    }

    /// <summary>
    /// PRV-07 (ADR 0043): a step's screenshot as people who must not uncover what is blurred may have it, for a copy
    /// (EDT-11) or a published version (COL-04). Without blurred regions it is the same file (ADR 0027); with them, the
    /// picture editors see, where they are drawn in, stored as a file of its own. The highlight, crop and annotations
    /// stay layers. Null when the screenshot's file is missing.
    /// </summary>
    public async Task<BakedImage?> BakeAsync(Step step, ContentStore content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(content);
        if (step is not { ImageBlobKey: { } key, ImageWidth: { } width, ImageHeight: { } height })
        {
            return null;
        }

        var view = StepView.Parse(step.ViewJson);
        var layers = view with { Blurs = [], Redactions = [] };
        var json = layers.IsEmpty && layers.Highlight is null ? null : layers.Normalize(width, height).ToJson();
        if (!view.BlurredRegions.Any())
        {
            return new BakedImage(key, width, height, json, Baked: false);
        }

        var rendition = await EnsureRenditionAsync(step, RenditionSizes.Editor, cancellationToken);
        if (rendition is null)
        {
            return null;
        }

        await using var stream = await blobs.OpenReadAsync(rendition.BlobKey, cancellationToken);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        var stored = await content.StoreAsync(buffer.ToArray(), "webp", cancellationToken);
        return new BakedImage(stored, rendition.Width, rendition.Height, json, Baked: true);
    }

    /// <summary>The width of a step's flattened image at full size: the crop's, if it has one.</summary>
    public static int RenderedWidth(Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step is { ImageWidth: { } width, ImageHeight: { } height }
            ? StepView.Parse(step.ViewJson).Normalize(width, height).RenderedSize(width, height).Width
            : 0;
    }

    private Task<ImageRendition?> FindAsync(byte[] hash, int version, int size, CancellationToken cancellationToken) =>
        db.ImageRenditions.AsNoTracking().SingleOrDefaultAsync(r => r.SourceHash == hash && r.RendererVersion == version && r.Size == size, cancellationToken);

    private StepImage ToImage(Guid guideId, ImageRendition rendition, MediaAudience audience) =>
        new(signer.CreateUrl(rendition.BlobKey, audience, MediaContext.ForGuide(guideId)), rendition.Width, rendition.Height, IsOriginal: false);
}
