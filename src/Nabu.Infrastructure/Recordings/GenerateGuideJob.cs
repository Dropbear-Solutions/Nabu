using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Generation;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Recordings;

/// <summary>GEN-01: turns a completed recording into a guide.</summary>
public sealed record GenerateGuideJob(Guid RecordingId) : IJobPayload
{
    public static string JobType => "recording.generate";

    public static int MaxAttempts => 3;
}

/// <summary>
/// GEN-01 to GEN-06: plans the steps and section headings, stores each screenshot by its content (ADR 0027), and saves
/// the guide, its rows and the recording's new state in one transaction. The guide takes the recording's id, so a
/// retried job stores the same blobs and can never create a second guide. GEN-07 rendering is queued in the same
/// transaction.
/// </summary>
internal sealed class GenerateGuideJobHandler(
    NabuDbContext db,
    IBlobStore blobs,
    ContentStore content,
    GuidePlanner planner,
    RichTextSanitizer sanitizer,
    IJobQueue jobs,
    FolderService folders,
    Privacy.RedactionService redactions,
    IDomainEvents domainEvents,
    TimeProvider time,
    ILogger<GenerateGuideJobHandler> logger) : IJobHandler<GenerateGuideJob>
{
    public const string GenericFailure = "The guide could not be generated. Try recording again.";

    /// <summary>Stored in English and translated when shown (StoredText in the web project lists them).</summary>
    public const string NoLongerAllowed = "You can no longer create guides in this workspace.";

    public const string NoSteps = "No steps were recorded: clicks on empty parts of a page are skipped.";

    public async Task HandleAsync(GenerateGuideJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(context);
        var recording = await db.Recordings.SingleOrDefaultAsync(r => r.Id == payload.RecordingId, cancellationToken);
        if (recording is not { Status: RecordingStatus.Generating })
        {
            return;
        }

        try
        {
            if (await GenerateAsync(recording, cancellationToken) is { } refusal)
            {
                // Nothing can be retried, so the screenshots are deleted straight away.
                await FailAsync(recording.Id, refusal, cancellationToken);
                await RecordingStorage.DeleteEventsAsync(db, blobs, recording.Id, cancellationToken);
                return;
            }
        }
        catch (Exception) when (context.Attempt >= GenerateGuideJob.MaxAttempts && !cancellationToken.IsCancellationRequested)
        {
            await FailAsync(recording.Id, GenericFailure, CancellationToken.None);
            throw;
        }

        await RecordingStorage.DeleteEventsAsync(db, blobs, recording.Id, cancellationToken);
    }

    /// <summary>Creates the guide, or returns why it cannot be created (a reason for the person who recorded).</summary>
    private async Task<string?> GenerateAsync(Recording recording, CancellationToken cancellationToken)
    {
        var role = await db.WorkspaceMembers
            .Where(m => m.WorkspaceId == recording.WorkspaceId && m.UserId == recording.UserId)
            .Select(m => (WorkspaceRole?)m.Role)
            .SingleOrDefaultAsync(cancellationToken);
        if (role is not { } current || !WorkspacePermissions.CanRecord(current))
        {
            return NoLongerAllowed;
        }

        var rows = await db.RecordingEvents.AsNoTracking()
            .Where(e => e.RecordingId == recording.Id)
            .OrderBy(e => e.Sequence)
            .ToListAsync(cancellationToken);
        var events = rows
            .Select(r => new PlannerEvent(
                RecordedEvent.FromStoredJson(r.EventJson),
                r is { ImageBlobKey: { } key, ImageWidth: { } width, ImageHeight: { } height } ? new EventImage(key, width, height) : null))
            .ToList();

        // L10N-03: the steps and the title are written in the language of the person who recorded, whoever's request
        // started the job; L10N-06 (ADR 0080): a date in the title is the day in their time zone, in their culture.
        var recorder = await db.Users.Where(u => u.Id == recording.UserId).Select(u => new { u.Culture, u.TimeZone }).SingleOrDefaultAsync(cancellationToken);
        GuidePlan plan;
        using (CultureScope.For(recorder?.Culture))
        {
            plan = planner.Plan(events, recording.CompletedUtc ?? time.GetUtcNow().UtcDateTime, recorder?.TimeZone);
        }

        if (plan.Steps.Count == 0)
        {
            return NoSteps;
        }

        // GEN-05: whether this workspace's new guides start with each screenshot zoomed to what was clicked.
        var autoZoom = await db.Workspaces.Where(w => w.Id == recording.WorkspaceId).Select(w => w.AutoZoom).SingleAsync(cancellationToken);

        // PRV-03, PRV-06 (ADR 0042): what this workspace detects, and masks in step text.
        var redaction = await redactions.ForWorkspaceAsync(recording.WorkspaceId, cancellationToken);
        var screenshots = new List<(Step Step, byte[] Image)>();

        var now = time.GetUtcNow().UtcDateTime;
        var guide = new Guide
        {
            Id = recording.Id,
            WorkspaceId = recording.WorkspaceId,
            OwnerId = recording.UserId,
            FolderId = await folders.EnsurePersonalFolderAsync(recording.WorkspaceId, recording.UserId, cancellationToken),

            // PRV-06: the title is made from what was clicked (GEN-04), so it is masked like the steps' text, before it
            // reaches the GuideCreated event, the audit log and webhooks.
            Title = MaskTitle(plan.Title, redaction),
            Language = GuideLanguages.For(recorder?.Culture),
            DescriptionHtml = string.Empty,
            DescriptionText = string.Empty,
            SourceDomain = plan.SourceDomain is { Length: <= Guide.SourceDomainMaxLength } domain ? domain : null,
            SourceApp = plan.SourceApp is { Length: > 0 and <= Guide.SourceAppMaxLength } app ? app : null,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        // GEN-06: each section heading goes just before the first step of its section.
        var sections = plan.Sections.ToDictionary(s => s.FirstStep, s => s.Title);
        var order = 0;
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            if (sections.TryGetValue(i, out var section))
            {
                guide.Steps.Add(ToSection(guide, redaction.Mask(section) ?? section, order++, now));
            }

            var (step, image) = await ToStepAsync(guide, plan.Steps[i], order++, autoZoom, redaction, now, cancellationToken);
            guide.Steps.Add(step);
            if (image is not null)
            {
                screenshots.Add((step, image));
            }
        }

        // PRV-03 (ADR 0042): every screenshot is checked before the guide is saved, so nobody but the workspace's Owners
        // and Admins ever sees one unredacted. Several at once, as many as the OCR engine allows.
        await Parallel.ForEachAsync(screenshots, cancellationToken, async (item, ct) =>
        {
            var found = await redactions.DetectAsync(item.Image, item.Step.ImageWidth!.Value, item.Step.ImageHeight!.Value, redaction, ct);
            if (found.Count > 0)
            {
                var view = StepView.Parse(item.Step.ViewJson) with { Redactions = found };
                item.Step.ViewJson = view.Normalize(item.Step.ImageWidth.Value, item.Step.ImageHeight.Value).ToJson();
            }
        });

        // PRV-07 (ADR 0043): what the detectors blurred can be reviewed until the workspace's review time has passed;
        // then it is flattened into the screenshot.
        foreach (var (step, _) in screenshots.Where(s => StepView.Parse(s.Step.ViewJson).BlurredRegions.Any()))
        {
            step.FlattenDueUtc = now.AddDays(redaction.ReviewDays);
        }

        db.Guides.Add(guide);
        recording.Status = RecordingStatus.Complete;
        recording.GuideId = guide.Id;
        jobs.Enqueue(new RenderStepImagesJob(guide.Id), workspaceId: guide.WorkspaceId);
        domainEvents.Raise(new GuideCreated(guide.Id, guide.Title, GuideSources.Recording) { WorkspaceId = guide.WorkspaceId, ActorUserId = guide.OwnerId });
        await db.SaveChangesAsync(cancellationToken);
        Observability.NabuTelemetry.GuidesGenerated.Add(1);
        logger.LogInformation("Recording {RecordingId} became guide {GuideId} with {Count} steps in {Sections} sections.", recording.Id, guide.Id, plan.Steps.Count, plan.Sections.Count);
        return null;
    }

    /// <summary>PRV-06: the planned title with what the detectors find masked, within <see cref="Guide.TitleMaxLength"/>.</summary>
    private static string MaskTitle(string title, Privacy.WorkspaceRedaction redaction)
    {
        var masked = redaction.Mask(title) ?? title;
        return masked.Length <= Guide.TitleMaxLength ? masked : masked[..Guide.TitleMaxLength];
    }

    /// <summary>
    /// GEN-06 (ADR 0033): a section heading. Its title (a page title or site name from the recording) is the row's
    /// instruction, encoded and sanitised like any step text; it has no image, view, target or typed value.
    /// </summary>
    private Step ToSection(Guide guide, string title, int index, DateTime now)
    {
        var heading = sanitizer.Sanitize(RichTextSanitizer.Paragraph(title));
        return new Step
        {
            GuideId = guide.Id,
            SortOrder = index,
            Kind = StepKind.Section,
            ActionType = StepActionType.Manual,
            InstructionHtml = heading.Html,
            InstructionText = heading.Text,
            CreatedUtc = now,
            UpdatedUtc = now,
        };
    }

    /// <summary>
    /// A planned step as a row, with its screenshot stored (returned too, for the redaction check). PRV-06: what the
    /// detectors find in its text, typed value, page title and address is masked.
    /// </summary>
    private async Task<(Step Step, byte[]? Image)> ToStepAsync(
        Guide guide,
        PlannedStep planned,
        int index,
        bool autoZoom,
        Privacy.WorkspaceRedaction redaction,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var instruction = sanitizer.Sanitize(redaction.Mask(planned.Text.Html));
        var step = new Step
        {
            GuideId = guide.Id,
            SortOrder = index,
            ActionType = planned.ActionType,
            InstructionHtml = instruction.Html,
            InstructionText = instruction.Text,
            // PRV-06: the target keeps the element's label, text and selector (a desktop control's name): masked too, as
            // it is copied into versions and workspace files.
            TargetJson = StepTarget.Mask(planned.TargetJson, text => redaction.Mask(text) ?? text) is { Length: <= Step.TargetJsonMaxLength } target ? target : null,
            PageUrl = redaction.Mask(planned.PageUrl),
            PageTitle = redaction.Mask(planned.PageTitle),
            TypedValue = redaction.Mask(planned.TypedValue),
            NeedsReview = planned.Text.NeedsReview,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        byte[]? bytes = null;
        if (planned.Image is { } image)
        {
            (step.ImageBlobKey, bytes) = await CopyImageAsync(image.BlobKey, cancellationToken);
            step.ImageWidth = image.Width;
            step.ImageHeight = image.Height;
            // GEN-05 (ADR 0033, amended): the crop around what was clicked is stored as a suggestion for every step,
            // and applied only where the workspace has auto zoom on; the editor applies or removes it with one button.
            var view = (StepView.Default with { Highlight = planned.Highlight }).WithSuggestedCrop(image.Width, image.Height);

            // The crop is a layer like any other. The screenshot is stored whole, renditions and thumbnails follow the
            // view, and editors can change or remove the crop in the image editor.
            if (autoZoom)
            {
                view = view.WithAutoZoom(image.Width, image.Height);
            }

            step.ViewJson = view.Normalize(image.Width, image.Height).ToJson();
        }

        return (step, bytes);
    }

    /// <summary>
    /// Stores an uploaded screenshot by its content. A retry stores it under the same key; a screenshot of a guide that
    /// is never saved is removed by the storage clean-up.
    /// </summary>
    private async Task<(string Key, byte[] Bytes)> CopyImageAsync(string uploadKey, CancellationToken cancellationToken)
    {
        await using var source = await blobs.OpenReadAsync(uploadKey, cancellationToken)
            ?? throw new InvalidOperationException("A screenshot of the recording is missing from the blob store.");
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        return (await content.StoreAsync(bytes, "webp", cancellationToken), bytes);
    }

    private async Task FailAsync(Guid recordingId, string reason, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        await db.Recordings
            .Where(r => r.Id == recordingId && r.Status == RecordingStatus.Generating)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, RecordingStatus.Failed).SetProperty(r => r.FailureReason, reason), cancellationToken);
        logger.LogWarning("Recording {RecordingId} could not be turned into a guide: {Reason}", recordingId, reason);
    }
}

/// <summary>
/// GEN-07 and NFR-04: renders every step's flattened image at every size ahead of time, so viewers never wait. Queued
/// after generation and after every change to a guide's images or layers.
/// </summary>
public sealed record RenderStepImagesJob(Guid GuideId) : IJobPayload
{
    public static string JobType => "guide.render-images";

    public static int MaxAttempts => 3;
}

internal sealed class RenderStepImagesJobHandler(NabuDbContext db, GuideMediaService media) : IJobHandler<RenderStepImagesJob>
{
    public async Task HandleAsync(RenderStepImagesJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        // Rows without an image (text-only steps, GEN-06 section headings) have nothing to render.
        var steps = await db.Steps.AsNoTracking()
            .Where(s => s.GuideId == payload.GuideId && s.ImageBlobKey != null && db.Guides.Any(g => g.Id == s.GuideId && g.DeletedUtc == null))
            .OrderBy(s => s.SortOrder)
            .ToListAsync(cancellationToken);

        // The library's thumbnail first, then each step from the smallest size up.
        if (steps.Count > 0)
        {
            await media.EnsureRenditionAsync(steps[0], RenditionSizes.Thumbnail, cancellationToken);
        }

        foreach (var step in steps)
        {
            foreach (var size in RenditionSizes.For(GuideMediaService.RenderedWidth(step)))
            {
                await media.EnsureRenditionAsync(step, size, cancellationToken);
            }
        }
    }
}
