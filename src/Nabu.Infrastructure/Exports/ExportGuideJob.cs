using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Exports;

/// <summary>EXP-01, EXP-02 and EXP-09: builds one export.</summary>
public sealed record ExportGuideJob(Guid ExportId) : IJobPayload
{
    public static string JobType => "guide.export";

    public static int MaxAttempts => 3;
}

/// <summary>
/// Builds an export in a temporary folder and stores it as a blob. The requester's permission is checked again when
/// the job starts, so someone who lost access in the meantime gets nothing. Only flattened images are used (PRV-02).
/// Progress is saved and pushed to the requester as it goes: images 0–60%, the file 60–95%, storing it 95–100%.
/// </summary>
internal sealed class ExportGuideJobHandler(
    NabuDbContext db,
    IPermissionService permissions,
    GuideReaders readers,
    GuideMediaService media,
    IBlobStore blobs,
    IImageProcessor images,
    IEnumerable<IGuideExporter> exporters,
    IExportNotifier notifier,
    TimeProvider time,
    ILogger<ExportGuideJobHandler> logger) : IJobHandler<ExportGuideJob>
{
    public const string GenericFailure = "The export could not be created. Try again.";
    public const string NoAccess = "You can no longer open this guide.";
    public const string NotPublished = "This guide is waiting for approval; it can be exported once a version of it is approved.";

    /// <summary>Progress is saved and sent in steps of at least this much, so a long guide does not flood the database.</summary>
    private const int ProgressStep = 5;

    /// <summary>How many images of one export are made PNG at the same time: half the processors, up to four.</summary>
    private static readonly int ImageWorkers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    private static readonly ImageProcessingOptions PngOptions = new()
    {
        Format = ImageOutputFormat.Png,
        MaxWidth = 16_384,
        MaxHeight = 16_384,
        MaxInputBytes = 64 * 1024 * 1024,
    };

    public async Task HandleAsync(ExportGuideJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(context);
        var export = await db.ExportFiles.SingleOrDefaultAsync(e => e.Id == payload.ExportId, cancellationToken);
        if (export is not { Status: ExportStatus.Queued or ExportStatus.Running })
        {
            return;
        }

        var guide = await permissions.FindGuideAsync(export.GuideId, export.RequestedByUserId, cancellationToken);
        if (guide is null)
        {
            await FailAsync(export, NoAccess);
            return;
        }

        export.Status = ExportStatus.Running;
        export.Progress = 0;
        await db.SaveChangesAsync(cancellationToken);
        await notifier.ExportChangedAsync(export, cancellationToken);

        var work = Directory.CreateTempSubdirectory("nabu-export-");
        try
        {
            var progress = new ExportProgress((percent, token) => ReportAsync(export, percent, token));
            var file = Path.Combine(work.FullName, "export.out");
            var document = await WriteFileAsync(guide.Guide, export.Format, export.RequestedByUserId, work.FullName, file, progress, cancellationToken);

            var key = ExportFileNames.BlobKey(export.GuideId, export.Id, export.Format);
            await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                await blobs.PutAsync(key, input, cancellationToken);
            }

            var now = time.GetUtcNow().UtcDateTime;
            export.Status = ExportStatus.Succeeded;
            export.Progress = 100;
            export.BlobKey = key;
            export.FileName = ExportFileNames.For(document.Title, export.Format);
            export.CompletedUtc = now;
            export.ExpiresUtc = now + ExportFile.Lifetime;
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Export {ExportId} of guide {GuideId} as {Format} finished ({Bytes} bytes, {Steps} steps).",
                export.Id, export.GuideId, export.Format, new FileInfo(file).Length, document.StepCount);
            await notifier.ExportChangedAsync(export, cancellationToken);
        }
        catch (ExportUnavailableException ex)
        {
            await FailAsync(export, ex.Message);
        }
        catch (Exception ex) when (context.Attempt >= ExportGuideJob.MaxAttempts && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Export {ExportId} of guide {GuideId} failed on its last attempt.", export.Id, export.GuideId);
            await FailAsync(export, GenericFailure);
            throw;
        }
        finally
        {
            try
            {
                work.Delete(recursive: true);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "The temporary folder of export {ExportId} could not be deleted.", export.Id);
            }
        }
    }

    /// <summary>
    /// The guide as readers see it, with each step's flattened image written in <paramref name="folder"/>: as it is
    /// stored (lossless WebP) for PDF and HTML, which Chromium and every current browser read, and as PNG, which every
    /// tool reads, for the rest (NFR-05, ADR 0061). Section headings (GEN-06) come along as rows without a number or
    /// image. The renditions are found (or made) one after another, as they share the database, and then written side
    /// by side.
    /// </summary>
    private async Task<ExportDocument> LoadAsync(Guide guide, ReadableGuide readable, ExportFormat format, string folder, ExportProgress progress, CancellationToken cancellationToken)
    {
        var ownerName = await db.Users.Where(u => u.Id == guide.OwnerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        var steps = readable.Rows;
        var imageFolder = Directory.CreateDirectory(Path.Combine(folder, ExportImage.Folder)).FullName;
        var numbers = StepNumbers.Of(steps.Select(s => s.Kind));

        var renditions = new List<(int Index, int Number, ImageRendition Rendition)>();
        var found = progress.Part(0, 50);
        var withImages = Math.Max(1, steps.Count(s => s.ImageBlobKey is not null));
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].ImageBlobKey is not null && numbers[i] is { } number)
            {
                // PRV-02: the flattened rendition only, with blur, crop and highlight burnt in; never the original.
                if (await media.EnsureRenditionAsync(steps[i], RenditionSizes.Full, cancellationToken) is { } rendition)
                {
                    renditions.Add((i, number, rendition));
                }

                await found.ReportAsync(renditions.Count * 100 / withImages, cancellationToken);
            }
        }

        var images = new ExportImage?[steps.Count];
        var written = progress.Part(50, 100);
        var done = 0;
        using (var reporting = new SemaphoreSlim(1, 1))
        {
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = ImageWorkers, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(renditions, parallel, async (item, token) =>
            {
                images[item.Index] = await WriteImageAsync(steps[item.Index], item.Rendition, item.Number, imageFolder, KeepsWebP(format), token);

                // Progress is saved through the database, which takes one call at a time.
                await reporting.WaitAsync(token);
                try
                {
                    await written.ReportAsync(++done * 100 / renditions.Count, token);
                }
                finally
                {
                    reporting.Release();
                }
            });
        }

        var exported = steps.Select((step, i) => new ExportStep(
            step.Id, numbers[i], step.ActionType, step.InstructionHtml, step.InstructionText, step.PageUrl, step.PageTitle, step.TypedValue, images[i], step.Kind, step.CalloutStyle)
        {
            CopiedFrom = StepSource.Of(step),
        }).ToList();

        return new ExportDocument(
            guide.Id,
            readable.Title,
            readable.DescriptionHtml,
            readable.DescriptionText,
            ownerName,
            guide.SourceDomain,
            guide.Status,
            guide.CreatedUtc,
            readable.UpdatedUtc,
            time.GetUtcNow().UtcDateTime,
            imageFolder,
            exported)
        {
            Language = guide.Language,
            Branding = ExportBranding.AppliesTo(format)
                ? await LoadBrandingAsync(guide.WorkspaceId, imageFolder, cancellationToken)
                : ExportBranding.None,
        };
    }

    /// <summary>
    /// BRD-02 (ADR 0061): the workspace's name, colour and footer text, and its logo written as a PNG in
    /// <paramref name="folder"/>. A logo that cannot be read is left out rather than failing the export.
    /// </summary>
    private async Task<ExportBranding> LoadBrandingAsync(Guid workspaceId, string folder, CancellationToken cancellationToken)
    {
        var workspace = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId)
            .Select(w => new { w.Name, w.LogoBlobKey, w.BrandColour, w.ExportFooter }).SingleAsync(cancellationToken);
        ExportImage? logo = null;
        if (workspace.LogoBlobKey is { } key)
        {
            try
            {
                await using var source = await blobs.OpenReadAsync(key, cancellationToken);
                if (source is not null)
                {
                    var png = await images.ProcessAsync(source, PngOptions, cancellationToken);
                    await File.WriteAllBytesAsync(Path.Combine(folder, ExportBranding.LogoFileName), png.Data, cancellationToken);
                    logo = new ExportImage(ExportBranding.LogoFileName, png.Width, png.Height);
                }
            }
            catch (InvalidImageException ex)
            {
                logger.LogWarning(ex, "The logo of workspace {WorkspaceId} could not be read; exports are made without it.", workspaceId);
            }
        }

        return new ExportBranding(workspace.Name, logo, workspace.BrandColour, workspace.ExportFooter);
    }

    /// <summary>The step's flattened image as a file: copied as it is (WebP), or made PNG.</summary>
    private async Task<ExportImage?> WriteImageAsync(Step step, ImageRendition rendition, int number, string folder, bool webp, CancellationToken cancellationToken)
    {
        await using var source = await blobs.OpenReadAsync(rendition.BlobKey, cancellationToken);
        if (source is null)
        {
            logger.LogWarning("The flattened image of step {StepId} is missing; the step is exported without it.", step.Id);
            return null;
        }

        if (webp)
        {
            var copy = ExportImage.FileNameFor(number, ExportImage.WebPExtension);
            await using (var target = new FileStream(Path.Combine(folder, copy), FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            return new ExportImage(copy, rendition.Width, rendition.Height);
        }

        var png = await images.ProcessAsync(source, PngOptions, cancellationToken);
        var name = ExportImage.FileNameFor(number);
        await File.WriteAllBytesAsync(Path.Combine(folder, name), png.Data, cancellationToken);
        return new ExportImage(name, png.Width, png.Height);
    }

    /// <summary>PDF and HTML show the flattened images as they are stored; Chromium and every current browser read WebP.</summary>
    private static bool KeepsWebP(ExportFormat format) => format is ExportFormat.Pdf or ExportFormat.Html;

    private async Task ReportAsync(ExportFile export, int percent, CancellationToken cancellationToken)
    {
        if (percent < export.Progress + ProgressStep)
        {
            return;
        }

        export.Progress = percent;
        await db.ExportFiles.Where(e => e.Id == export.Id).ExecuteUpdateAsync(set => set.SetProperty(e => e.Progress, percent), cancellationToken);
        await notifier.ExportChangedAsync(export, cancellationToken);
    }

    /// <summary>Records the failure even if the job is being stopped, so the person is not left waiting.</summary>
    private async Task FailAsync(ExportFile export, string reason)
    {
        export.Status = ExportStatus.Failed;
        export.FailureReason = reason;
        export.CompletedUtc = time.GetUtcNow().UtcDateTime;
        await db.ExportFiles.Where(e => e.Id == export.Id).ExecuteUpdateAsync(
            set => set
                .SetProperty(e => e.Status, ExportStatus.Failed)
                .SetProperty(e => e.FailureReason, reason)
                .SetProperty(e => e.CompletedUtc, export.CompletedUtc),
            CancellationToken.None);
        await notifier.ExportChangedAsync(export, CancellationToken.None);
    }

    /// <summary>
    /// Writes the export of <paramref name="guide"/> in <paramref name="format"/> to <paramref name="file"/>, with its
    /// images in <paramref name="folder"/>, in the language of the person who asked for it. Progress: the images 0–60%,
    /// the file 60–95%. LIB-09: a bulk export writes each guide's file with it too (ADR 0032); the caller has checked
    /// that the person may still read the guide.
    /// </summary>
    /// <exception cref="ExportUnavailableException">This server cannot produce the format.</exception>
    internal async Task<ExportDocument> WriteFileAsync(
        Guide guide,
        ExportFormat format,
        Guid requesterId,
        string folder,
        string file,
        ExportProgress progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(progress);

        // COL-04 (ADR 0058): the guide as the requester reads it: readers of a guide whose folder requires approvals
        // export the version published for them.
        var seesDraft = await permissions.GetLevelAsync(requesterId, ItemRef.Guide(guide.Id), cancellationToken) >= AccessLevel.Edit;
        var readable = await readers.ReadAsync(guide, seesDraft, cancellationToken)
            ?? throw new ExportUnavailableException(NotPublished);
        var document = await LoadAsync(guide, readable, format, folder, progress.Part(0, 60), cancellationToken);
        var exporter = exporters.Single(e => e.Format == format);

        // L10N-01: the document's own words (step headings, "updated") in the language of the person who asked for it.
        var culture = await db.Users.Where(u => u.Id == requesterId).Select(u => u.Culture).SingleOrDefaultAsync(cancellationToken);
        await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        using (Localization.CultureScope.For(culture))
        {
            await exporter.WriteAsync(document, output, progress.Part(60, 95), cancellationToken);
        }

        return document;
    }
}
