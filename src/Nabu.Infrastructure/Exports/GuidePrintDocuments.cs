using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;

namespace Nabu.Infrastructure.Exports;

/// <summary>A guide ready for the browser's print view, with the address of each image it shows, by file name.</summary>
public sealed record PrintDocument(ExportDocument Document, IReadOnlyDictionary<string, string> ImageUrls)
{
    /// <summary>The address of <paramref name="image"/>; every image of <see cref="Document"/> has one.</summary>
    public string UrlOf(ExportImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return ImageUrls[image.FileName];
    }
}

/// <summary>
/// SHR-10 (ADR 0080): what the viewer's Print button prints: the guide as the person reads it (<see cref="ReadableGuide"/>:
/// the guide itself, or COL-04's published version), as an <see cref="ExportDocument"/>, so <see cref="GuidePrintView"/>
/// lays it out as it does the PDF, with the workspace's branding (BRD-02, BRD-04). Nothing is written to disk: each
/// step's image is the address the caller gives (the reader's own, which checks access on every request and leads to
/// the flattened image, PRV-02), and the logo a signed URL.
/// </summary>
public sealed class GuidePrintDocuments(NabuDbContext db, GuideMediaService media, IBlobStore blobs, MediaUrlSigner signer)
{
    private const string LogoName = "logo";

    public async Task<PrintDocument> LoadAsync(Guide guide, ReadableGuide readable, Func<Step, string> imageUrl, DateTime nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(readable);
        ArgumentNullException.ThrowIfNull(imageUrl);
        var ownerName = await db.Users.Where(u => u.Id == guide.OwnerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        var steps = readable.Rows;
        var numbers = StepNumbers.Of(steps.Select(s => s.Kind));
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new List<ExportStep>(steps.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            ExportImage? image = null;

            // The size of the full flattened image, which the address leads to; renditions are usually made already.
            if (step.ImageBlobKey is not null && numbers[i] is not null
                && await media.EnsureRenditionAsync(step, RenditionSizes.Full, cancellationToken) is { } rendition)
            {
                image = new ExportImage(step.Id.ToString("N"), rendition.Width, rendition.Height);
                urls[image.FileName] = imageUrl(step);
            }

            rows.Add(new ExportStep(step.Id, numbers[i], step.ActionType, step.InstructionHtml, step.InstructionText, step.PageUrl, step.PageTitle, step.TypedValue, image, step.Kind, step.CalloutStyle));
        }

        var workspace = await db.Workspaces.AsNoTracking().Where(w => w.Id == guide.WorkspaceId)
            .Select(w => new { w.Name, w.LogoBlobKey, w.BrandColour, w.ExportFooter, w.ShowNabuCredit }).SingleAsync(cancellationToken);
        ExportImage? logo = null;
        if (workspace.LogoBlobKey is { } key && await SizeOfAsync(key, cancellationToken) is { } size)
        {
            logo = new ExportImage(LogoName, size.Width, size.Height);
            urls[LogoName] = signer.CreateUrl(key);
        }

        var document = new ExportDocument(
            guide.Id,
            readable.Title,
            readable.DescriptionHtml,
            readable.DescriptionText,
            ownerName,
            guide.SourceDomain,
            guide.Status,
            guide.CreatedUtc,
            readable.UpdatedUtc,
            nowUtc,
            ExportImage.Folder,
            rows)
        {
            Language = guide.Language,
            Branding = new ExportBranding(workspace.Name, logo, workspace.BrandColour, workspace.ExportFooter, workspace.ShowNabuCredit),
        };
        return new PrintDocument(document, urls);
    }

    /// <summary>The logo's size, from its header; null when it cannot be read (the print view then goes without it).</summary>
    private async Task<(int Width, int Height)?> SizeOfAsync(string key, CancellationToken cancellationToken)
    {
        await using var stream = await blobs.OpenReadAsync(key, cancellationToken);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        buffer.Position = 0;
        using var codec = SkiaSharp.SKCodec.Create(buffer);
        return codec is null ? null : (codec.Info.Width, codec.Info.Height);
    }
}
