using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Imports;
using Nabu.Core.Jobs;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Privacy;
using Nabu.Infrastructure.Recordings;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Imports;

/// <summary>EXP-10: the guide an import made, how many steps it has, and how many screenshots could not be read.</summary>
public sealed record GuideImportResult(Guid GuideId, string Title, int Steps, int ScreenshotsNotImported);

/// <summary>
/// EXP-10 (ADR 0090): makes a guide from a file exported from Scribe, as PDF ("Export to PDF") or as a Word document
/// ("Export to Microsoft Word"). The person importing becomes the guide's owner and it is a draft, in the folder they
/// chose when they may add guides there, otherwise in their personal space. Each screenshot is checked and re-encoded
/// like an uploaded one, stored by its content (ADR 0027) and checked for sensitive text before the guide is saved
/// (PRV-03, ADR 0042), and the text is masked like recorded text (PRV-06); the guide and its rows are saved in one go,
/// so a failed import leaves nothing behind but stored screenshots, which the storage clean-up removes.
/// </summary>
public sealed class GuideImportService(
    NabuDbContext db,
    FolderService folders,
    IPermissionService permissions,
    IImageProcessor images,
    ContentStore content,
    RichTextSanitizer sanitizer,
    RedactionService redactions,
    IJobQueue jobs,
    IDomainEvents events,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<GuideImportService> logger)
{
    /// <summary>
    /// The largest file that can be imported, as for a page's video: under the 100 MB a request may have through a
    /// Cloudflare Tunnel, Nginx and IIS as Nabu sets them up. A Scribe export of a few hundred steps fits.
    /// </summary>
    public const long MaxFileBytes = 90L * 1024 * 1024;

    /// <summary>The most pages a PDF may have: two steps to a page, and room for long text.</summary>
    public const int MaxPages = Guide.MaxSteps * 2;

    /// <summary>
    /// The most bytes of pictures read from one file, before they are re-encoded: a Word document's pictures are
    /// compressed in it, and a crafted one could hold far more than it seems.
    /// </summary>
    private const long MaxImageBytesPerFile = 512L * 1024 * 1024;

    /// <summary>
    /// Imports <paramref name="file"/> as a new guide owned by <paramref name="userId"/>, or answers why it cannot be:
    /// the person may not create guides or add them to <paramref name="folderId"/>, or the file is not a Scribe export
    /// Nabu can read. A screenshot that cannot be read leaves its step without one, and is counted in the result.
    /// </summary>
    public async Task<OperationResult<GuideImportResult>> ImportAsync(
        Guid workspaceId,
        Guid userId,
        WorkspaceRole role,
        Stream file,
        string? fileName,
        Guid? folderId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!WorkspacePermissions.CanRecord(role))
        {
            return Fail(l["Viewers cannot create guides."]);
        }

        if (folderId is { } target && !(await db.Folders.AnyAsync(f => f.Id == target && f.WorkspaceId == workspaceId && f.DeletedUtc == null, cancellationToken)
            && await permissions.CanCreateInAsync(userId, target, cancellationToken)))
        {
            return Fail(l["You cannot add guides to this folder."]);
        }

        using var buffer = new MemoryStream();
        if (!await CopyLimitedAsync(file, buffer, cancellationToken))
        {
            return Fail(l["The file is too large: import a file of at most {0} MB.", MaxFileBytes / (1024 * 1024)]);
        }

        var started = Stopwatch.GetTimestamp();
        var format = FormatOf(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        ImportedDocument document;
        try
        {
            buffer.Position = 0;
            document = format switch
            {
                ImportFormat.Pdf => ScribePdfReader.Read(buffer, MaxPages, RecordingService.MaxImageBytes, MaxImageBytesPerFile, cancellationToken),
                ImportFormat.Word => ScribeWordReader.Read(buffer, RecordingService.MaxImageBytes, MaxImageBytesPerFile, cancellationToken),
                _ => throw new ImportFileException(ImportFileProblem.UnknownFormat),
            };
        }
        catch (ImportFileException ex)
        {
            logger.LogInformation(ex, "A file could not be imported into workspace {WorkspaceId} by {UserId}: {Problem}.", workspaceId, userId, ex.Problem);
            return Fail(ex.Problem switch
            {
                ImportFileProblem.UnknownFormat => l["Import a PDF or a Word document (.docx) exported from Scribe."],
                ImportFileProblem.Encrypted => l["The PDF is protected with a password. Export it from Scribe again without one, and import that file."],
                ImportFileProblem.TooManyPages => l["The PDF has more pages than a guide of {0} steps could fill.", Guide.MaxSteps],
                _ => l["The file could not be read. Export the guide from Scribe again, as PDF or as a Word document, and import that file."],
            });
        }

        var imported = document.Guide;
        if (imported.StepCount == 0)
        {
            return Fail(l["No numbered steps were found in the file. Import a guide exported from Scribe with Export to PDF or Export to Microsoft Word."]);
        }

        if (imported.Rows.Count > Guide.MaxSteps)
        {
            return Fail(l["A guide can have at most {0} steps.", Guide.MaxSteps]);
        }

        var guide = await CreateAsync(workspaceId, userId, folderId, imported, document.PropertiesTitle, fileName, cancellationToken);
        var notImported = await AddScreenshotsAsync(guide, imported, cancellationToken);

        db.Guides.Add(guide);
        jobs.Enqueue(new RenderStepImagesJob(guide.Id), workspaceId: workspaceId);
        events.Raise(new GuideCreated(guide.Id, guide.Title, GuideSources.Import) { WorkspaceId = workspaceId, ActorUserId = userId });
        await db.SaveChangesAsync(cancellationToken);

        var formatName = format == ImportFormat.Pdf ? "pdf" : "word";
        Observability.NabuTelemetry.GuidesImported.Add(1, new KeyValuePair<string, object?>("nabu.import.format", formatName));
        logger.LogInformation(
            "Guide {GuideId} imported from a {Format} file into workspace {WorkspaceId} by {UserId}: {Steps} steps, {Rows} rows, {NotImported} screenshots not imported, in {Elapsed} ms.",
            guide.Id,
            formatName,
            workspaceId,
            userId,
            imported.StepCount,
            guide.Steps.Count,
            notImported,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return OperationResult<GuideImportResult>.Ok(new GuideImportResult(guide.Id, guide.Title, imported.StepCount, notImported));
    }

    /// <summary>The guide and its rows, without screenshots yet; not added to the context.</summary>
    private async Task<Guide> CreateAsync(Guid workspaceId, Guid userId, Guid? folderId, ImportedGuide imported, string? propertiesTitle, string? fileName, CancellationToken cancellationToken)
    {
        // PRV-06 (ADR 0042): what the detectors find in the text is masked, as in recorded text, before it reaches the
        // GuideCreated event, the audit log and webhooks.
        var redaction = await redactions.ForWorkspaceAsync(workspaceId, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        var guide = new Guide
        {
            WorkspaceId = workspaceId,
            OwnerId = userId,
            FolderId = folderId ?? await folders.EnsurePersonalFolderAsync(workspaceId, userId, cancellationToken),
            Title = TitleOf(redaction.Mask(TitleText(imported, propertiesTitle, fileName)) ?? string.Empty),

            // L10N-03: the language of the person importing, as for a guide they wrote.
            Language = GuideLanguages.For(await db.Users.Where(u => u.Id == userId).Select(u => u.Culture).SingleOrDefaultAsync(cancellationToken)),
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        var description = Description(imported.Description, redaction);
        guide.DescriptionHtml = description.Html;
        guide.DescriptionText = description.Text;

        var order = 0;
        foreach (var row in imported.Rows)
        {
            var step = new Step
            {
                GuideId = guide.Id,
                SortOrder = order++,
                Kind = row.Kind,
                CalloutStyle = row.Kind == StepKind.Callout ? row.CalloutStyle ?? CalloutStyle.Note : null,
                ActionType = StepActionType.Manual,
                CreatedUtc = now,
                UpdatedUtc = now,
            };

            RichText text;
            if (row.Kind == StepKind.Section)
            {
                // GEN-06: a heading's title is plain text on one line.
                var title = ImportedGuide.Clean(redaction.Mask(row.Text.Text) ?? string.Empty);
                text = sanitizer.Sanitize(RichTextSanitizer.Paragraph(title.Length > Step.SectionTitleMaxLength ? title[..Step.SectionTitleMaxLength] : title));
            }
            else
            {
                text = Instruction(row.Text, redaction);
            }

            if (row.Kind == StepKind.Step)
            {
                var action = ImportedText.ActionOf(row.Text);
                step.ActionType = action.ActionType;
                step.PageUrl = redaction.Mask(action.PageUrl);
            }

            step.InstructionHtml = text.Html;
            step.InstructionText = text.Text;
            guide.Steps.Add(step);
        }

        // LIB-05: the site of the first address the guide goes to, as for a recorded guide.
        guide.SourceDomain = ImportedText.SourceDomainOf(guide.Steps.Select(s => s.PageUrl));
        return guide;
    }

    /// <summary>
    /// Checks, re-encodes and stores each step's screenshot, several at a time, and finds what is sensitive in it
    /// (PRV-03); answers how many could not be read. Only the storing is one at a time, as it uses the database.
    /// </summary>
    private async Task<int> AddScreenshotsAsync(Guide guide, ImportedGuide imported, CancellationToken cancellationToken)
    {
        var redaction = await redactions.ForWorkspaceAsync(guide.WorkspaceId, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        var work = guide.Steps.Zip(imported.Rows).Where(p => p.Second.Image is not null).ToList();
        var notImported = 0;
        using var storing = new SemaphoreSlim(1, 1);
        var parallel = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        await Parallel.ForEachAsync(work, parallel, async (item, ct) =>
        {
            var (step, row) = item;
            if (row.Image!.Data is not { } data)
            {
                Interlocked.Increment(ref notImported);
                return;
            }

            ProcessedImage processed;
            try
            {
                using var input = new MemoryStream(data, writable: false);
                processed = await images.ProcessAsync(input, RecordingService.ScreenshotOptions, ct);
            }
            catch (InvalidImageException)
            {
                Interlocked.Increment(ref notImported);
                return;
            }

            var found = await redactions.DetectAsync(processed.Data, processed.Width, processed.Height, redaction, ct);
            string key;
            await storing.WaitAsync(ct);
            try
            {
                key = await content.StoreAsync(processed.Data, "webp", ct);
            }
            finally
            {
                storing.Release();
            }

            step.ImageBlobKey = key;
            step.ImageWidth = processed.Width;
            step.ImageHeight = processed.Height;
            if (found.Count > 0)
            {
                step.ViewJson = (StepView.Default with { Redactions = found }).Normalize(processed.Width, processed.Height).ToJson();

                // PRV-07 (ADR 0043): what was blurred can be reviewed for the workspace's review time, then is flattened.
                if (StepView.Parse(step.ViewJson).BlurredRegions.Any())
                {
                    step.FlattenDueUtc = now.AddDays(redaction.ReviewDays);
                }
            }
        });

        return notImported;
    }

    /// <summary>The title the file's text gives, or its properties, or its name; "Untitled guide" without any.</summary>
    private string TitleText(ImportedGuide imported, string? propertiesTitle, string? fileName)
    {
        var name = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName ?? string.Empty));
        return new[] { imported.Title, propertiesTitle, name }
            .Select(t => ImportedGuide.Clean(new string([.. (t ?? string.Empty).Where(c => !char.IsControl(c))])))
            .FirstOrDefault(t => t.Length > 0) ?? l["Untitled guide"].Value;
    }

    private string TitleOf(string text)
    {
        var title = ImportedGuide.Clean(text);
        return title.Length == 0 ? l["Untitled guide"].Value
            : title.Length > Guide.TitleMaxLength ? title[..Guide.TitleMaxLength].TrimEnd()
            : title;
    }

    /// <summary>The description's paragraphs, as many as fit in a guide's description.</summary>
    private RichText Description(IReadOnlyList<ImportedParagraph> paragraphs, WorkspaceRedaction redaction)
    {
        for (var count = paragraphs.Count; count > 0; count--)
        {
            var description = sanitizer.Sanitize(redaction.Mask(ImportedText.ToHtml(paragraphs.Take(count))));
            if (description.Text.Length <= Guide.DescriptionMaxLength && description.Html.Length <= Guide.DescriptionMaxLength * 2)
            {
                return description;
            }
        }

        return RichText.Empty;
    }

    /// <summary>A step's or callout's text, cut to what a step may hold (as plain text, if its links make it too long).</summary>
    private RichText Instruction(ImportedParagraph paragraph, WorkspaceRedaction redaction)
    {
        var text = sanitizer.Sanitize(redaction.Mask(ImportedText.ToHtml(paragraph)));
        if (text.Text.Length <= Step.InstructionMaxLength && text.Html.Length <= Step.InstructionMaxLength * 2)
        {
            return text;
        }

        var plain = ImportedGuide.Clean(redaction.Mask(paragraph.Text) ?? string.Empty);
        return sanitizer.Sanitize(RichTextSanitizer.Paragraph(plain.Length > Step.InstructionMaxLength ? plain[..Step.InstructionMaxLength] : plain));
    }

    private static async Task<bool> CopyLimitedAsync(Stream source, MemoryStream target, CancellationToken cancellationToken)
    {
        var chunk = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (target.Length + count > MaxFileBytes)
            {
                return false;
            }

            target.Write(chunk, 0, count);
        }

        return true;
    }

    /// <summary>What the file is, by its first bytes: a PDF (its header may follow some junk) or a zip, as a .docx is.</summary>
    internal static ImportFormat FormatOf(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("PK\u0003\u0004"u8))
        {
            return ImportFormat.Word;
        }

        return bytes[..Math.Min(bytes.Length, 1024)].IndexOf("%PDF-"u8) >= 0 ? ImportFormat.Pdf : ImportFormat.Unknown;
    }

    private static OperationResult<GuideImportResult> Fail(string error) => OperationResult<GuideImportResult>.Fail(error);
}

/// <summary>EXP-10: the kinds of file an import reads.</summary>
internal enum ImportFormat
{
    Unknown,
    Pdf,
    Word,
}
