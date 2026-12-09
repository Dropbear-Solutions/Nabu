using Microsoft.EntityFrameworkCore;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Pages;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Pages;

/// <summary>
/// GEN-07, NFR-04 and PAG-02 (ADR 0080): renders the smaller copies of a page's images ahead of time, as
/// <see cref="Recordings.RenderStepImagesJob"/> does for steps, so readers never wait for them. Queued when an image is
/// uploaded to a page. The full size is the uploaded image itself and needs nothing.
/// </summary>
public sealed record RenderPageImagesJob(Guid PageId) : IJobPayload
{
    public static string JobType => "page.render-images";

    public static int MaxAttempts => 3;
}

internal sealed class RenderPageImagesJobHandler(NabuDbContext db, GuideMediaService media) : IJobHandler<RenderPageImagesJob>
{
    public async Task HandleAsync(RenderPageImagesJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var blocks = await db.PageBlocks.AsNoTracking()
            .Where(b => b.PageId == payload.PageId && b.Kind == PageBlockKind.Image && b.FileKey != null && b.Width != null
                && db.Pages.Any(p => p.Id == b.PageId && p.DeletedUtc == null))
            .OrderBy(b => b.SortOrder)
            .ToListAsync(cancellationToken);
        foreach (var block in blocks)
        {
            foreach (var size in RenditionSizes.For(block.Width!.Value).Where(s => s != RenditionSizes.Full))
            {
                await media.EnsureRenditionAsync(block, size, cancellationToken);
            }
        }
    }
}
