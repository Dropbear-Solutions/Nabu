using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Privacy;
using Nabu.Infrastructure.Recordings;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Guides;

/// <summary>How a step command ended.</summary>
public enum StepOutcome
{
    Saved,

    /// <summary>The step is not in this guide (or was deleted).</summary>
    NotFound,

    /// <summary>The input was refused; <see cref="StepResult.Error"/> says why.</summary>
    Invalid,

    /// <summary>EDT-05: someone else changed the step or the list of steps first.</summary>
    Conflict,
}

/// <summary>Where a row is in its guide, and its current row version. A section heading has no number (GEN-06).</summary>
public sealed record StepPosition(Guid Id, int? Number, byte[] RowVersion);

/// <summary>Changes to a step (EDT-01, IMG-01 to IMG-03). Null leaves a field as it is.</summary>
public sealed record StepChanges(string? InstructionHtml = null, StepView? View = null, CalloutStyle? CalloutStyle = null);

/// <summary>
/// EDT-03, EDT-07 and EDT-08: a row to add after <paramref name="AfterStepId"/> (first when null): a manual step, a
/// section heading (its title in <paramref name="InstructionHtml"/>) or a callout of <paramref name="CalloutStyle"/>.
/// </summary>
public sealed record NewStep(Guid? AfterStepId, string? InstructionHtml, StepKind Kind = StepKind.Step, CalloutStyle? CalloutStyle = null);

/// <summary>
/// The result of a step command. Every saved change also touches the guide (its <c>UpdatedUtc</c>, so the library
/// sorts it first), which changes the guide's row version: <see cref="GuideRowVersion"/> is the new one.
/// <see cref="Order"/> lists every step with its number and row version after the change, because moving one step
/// changes the row versions of the steps it moved past. EDT-06 (ADR 0056): <see cref="ImageUndo"/> is the token that
/// brings back the screenshot a change replaced or removed (<see cref="StepImageTokens"/>).
/// </summary>
public sealed record StepResult(
    StepOutcome Outcome,
    string? Error = null,
    Step? Step = null,
    byte[]? GuideRowVersion = null,
    IReadOnlyList<StepPosition>? Order = null,
    IReadOnlyList<Step>? Added = null,
    string? ImageUndo = null)
{
    public static StepResult NotFound { get; } = new(StepOutcome.NotFound);

    public static StepResult Invalid(string error) => new(StepOutcome.Invalid, error);

    public static StepResult Conflict(string error) => new(StepOutcome.Conflict, error);
}

/// <summary>
/// EDT-01 to EDT-03, IMG-01 to IMG-03, IMG-08, PRV-02: commands on the steps of a guide. Callers pass a
/// <see cref="GuideAccess"/>; each command checks <see cref="GuideAccess.CanEdit"/> again and only ever touches steps of
/// that guide, so a step ID from another guide is simply not found (SEC-15). GEN-06 and EDT-08 (ADR 0033): a section
/// heading is a row like a step, renamed through <see cref="UpdateAsync"/> and removed through <see cref="DeleteAsync"/>
/// (its steps stay); it cannot be duplicated or given an image, as adding sections comes with the rest of EDT-08.
/// </summary>
public sealed class StepService(
    NabuDbContext db,
    RichTextSanitizer sanitizer,
    IImageProcessor images,
    ContentStore content,
    IJobQueue jobs,
    IDomainEvents events,
    Privacy.RedactionService redactions,
    GuideMediaService media,
    Permissions.IPermissionService permissions,
    GuideReaders readers,
    VersionBaseline baseline,
    StepImageTokens imageTokens,
    IBlobStore blobs,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<StepService> logger)
{
    /// <summary>EDT-11: the most rows one insert from another guide copies.</summary>
    public const int MaxCopiedRows = 200;

    /// <summary>How long a deleted step can be restored; afterwards <see cref="PurgeDeletedStepJob"/> removes it.</summary>
    public static readonly TimeSpan UndoWindow = TimeSpan.FromHours(1);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// EDT-01, IMG-01 to IMG-03: changes a step's text or image layers if nobody else saved it since
    /// <paramref name="rowVersion"/>. For a section heading the text is its title: plain text on one line (GEN-06).
    /// </summary>
    public async Task<StepResult> UpdateAsync(GuideAccess access, Guid stepId, StepChanges changes, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(changes);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var step = await FindAsync(access, stepId, cancellationToken);
        if (step is null)
        {
            return StepResult.NotFound;
        }

        List<string> fields = [];
        if (changes.CalloutStyle is { } style)
        {
            if (step.Kind != StepKind.Callout || !Enum.IsDefined(style))
            {
                return StepResult.Invalid(l["Only callouts have a style."]);
            }

            if (step.CalloutStyle != style)
            {
                fields.Add(StepFields.Style);
            }

            step.CalloutStyle = style;
        }

        if (changes.InstructionHtml is not null)
        {
            RichText instruction;
            var refused = step.Kind == StepKind.Section
                ? ValidateSectionTitle(changes.InstructionHtml, out instruction)
                : ValidateInstruction(changes.InstructionHtml, out instruction, step.Kind == StepKind.Step);
            if (refused is { } error)
            {
                return StepResult.Invalid(error);
            }

            if (!string.Equals(instruction.Html, step.InstructionHtml, StringComparison.Ordinal))
            {
                fields.Add(StepFields.Text);
            }

            step.InstructionHtml = instruction.Html;
            step.InstructionText = instruction.Text;

            // GEN-02: a person has now looked at the text.
            step.NeedsReview = false;
        }

        var imageChanged = false;
        if (changes.View is { } view)
        {
            if (step is not { ImageBlobKey: not null, ImageWidth: { } width, ImageHeight: { } height })
            {
                return StepResult.Invalid(l["This step has no image."]);
            }

            // IMG-08: only the layers change; the original image is never touched. PRV-03 (ADR 0043): of the regions the
            // detectors found, the client can only remove some (Remove) or keep them (Keep): never add, move or relabel one.
            // GEN-05 (ADR 0033, amended): the suggested crop is generation's; a client applies it as the crop, never sets it.
            var current = StepView.Parse(step.ViewJson);
            var json = (view with { Redactions = current.WithReviewFrom(view).Redactions, SuggestedCrop = current.SuggestedCrop }).Normalize(width, height).ToJson();
            imageChanged = json != step.ViewJson;
            step.ViewJson = json;
            if (imageChanged)
            {
                fields.Add(StepFields.Layers);
                await ScheduleFlattenAsync(access, step, cancellationToken);
            }
        }

        step.UpdatedUtc = Now;
        db.Entry(step).Property(s => s.RowVersion).OriginalValue = rowVersion;
        if (fields.Count > 0)
        {
            Raise(access, new StepEdited(access.Guide.Id, step.Id, fields));
        }

        return await SaveAsync(access, step, imageChanged, cancellationToken);
    }

    /// <summary>
    /// EDT-03, EDT-07 and EDT-08: adds a manual step, a section heading or a callout after the step the request names,
    /// or first. A heading needs a title; a callout without a style is a tip.
    /// </summary>
    public async Task<StepResult> InsertAsync(GuideAccess access, NewStep request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(request);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        if (!Enum.IsDefined(request.Kind) || (request.CalloutStyle is { } style && (request.Kind != StepKind.Callout || !Enum.IsDefined(style))))
        {
            return StepResult.Invalid(l["Only callouts have a style."]);
        }

        if (await CheckRoomAsync(access, cancellationToken) is { } full)
        {
            return full;
        }

        var html = request.InstructionHtml ?? string.Empty;
        var refused = request.Kind == StepKind.Section
            ? ValidateSectionTitle(html, out var instruction)
            : ValidateInstruction(html, out instruction, request.Kind == StepKind.Step);
        if (refused is { } error)
        {
            return StepResult.Invalid(error);
        }

        var sortOrder = 0;
        if (request.AfterStepId is { } after)
        {
            if (await db.Steps.Where(s => s.Id == after && s.GuideId == access.Guide.Id).Select(s => (int?)s.SortOrder).SingleOrDefaultAsync(cancellationToken) is not { } anchor)
            {
                return StepResult.Conflict(l["The step to add after was deleted in the meantime."]);
            }

            sortOrder = anchor + 1;
        }

        var now = Now;
        var step = new Step
        {
            GuideId = access.Guide.Id,
            SortOrder = sortOrder,
            ActionType = StepActionType.Manual,
            Kind = request.Kind,
            CalloutStyle = request.Kind == StepKind.Callout ? request.CalloutStyle ?? CalloutStyle.Tip : null,
            InstructionHtml = instruction.Html,
            InstructionText = instruction.Text,
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        Raise(access, new StepAdded(access.Guide.Id, step.Id));
        var result = await InsertAtAsync(access, step, imageChanged: false, cancellationToken);
        logger.LogInformation("Step {StepId} ({Kind}) added to guide {GuideId} by {UserId}.", step.Id, step.Kind, access.Guide.Id, access.UserId);
        return result;
    }

    /// <summary>EDT-02: copies a step, image and layers included, and puts the copy right after it.</summary>
    public async Task<StepResult> DuplicateAsync(GuideAccess access, Guid stepId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var source = await db.Steps.AsNoTracking().SingleOrDefaultAsync(s => s.Id == stepId && s.GuideId == access.Guide.Id, cancellationToken);
        if (source is null)
        {
            return StepResult.NotFound;
        }

        if (source.Kind == StepKind.Section)
        {
            // EDT-08: a heading is added with its own button; a copy of one would only split its group in two.
            return StepResult.Invalid(l["Only steps and callouts can be duplicated."]);
        }

        if (await CheckRoomAsync(access, cancellationToken) is { } full)
        {
            return full;
        }

        var now = Now;
        var copy = new Step
        {
            GuideId = source.GuideId,
            SortOrder = source.SortOrder + 1,
            ActionType = source.ActionType,
            Kind = source.Kind,
            CalloutStyle = source.CalloutStyle,
            InstructionHtml = source.InstructionHtml,
            InstructionText = source.InstructionText,
            TargetJson = source.TargetJson,
            PageUrl = source.PageUrl,
            PageTitle = source.PageTitle,
            TypedValue = source.TypedValue,
            ImageWidth = source.ImageWidth,
            ImageHeight = source.ImageHeight,
            ViewJson = source.ViewJson,
            NeedsReview = source.NeedsReview,

            // EDT-11: a copy of a row copied from another guide came from there too.
            SourceGuideId = source.SourceGuideId,
            SourceStepId = source.SourceStepId,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        // ADR 0027: images are content-addressed and never change, so the copy shows the same blob (and, with the same
        // layers, the same renditions). Deleting either step never deletes the image while the other still shows it.
        // PRV-07 (ADR 0043): the copy is in the same state of review, with the same original kept, if any.
        copy.ImageBlobKey = source.ImageBlobKey;
        copy.OriginalBlobKey = source.OriginalBlobKey;
        copy.ImageFlattenedUtc = source.ImageFlattenedUtc;
        copy.FlattenDueUtc = source.FlattenDueUtc;

        Raise(access, new StepAdded(access.Guide.Id, copy.Id));
        return await InsertAtAsync(access, copy, imageChanged: copy.ImageBlobKey is not null, cancellationToken);
    }

    /// <summary>
    /// EDT-02: deletes a step. It disappears everywhere at once but can be restored with <see cref="RestoreAsync"/>
    /// for <see cref="UndoWindow"/>; then a job removes it and its images for good.
    /// </summary>
    public async Task<StepResult> DeleteAsync(GuideAccess access, Guid stepId, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var step = await FindAsync(access, stepId, cancellationToken);
        if (step is null)
        {
            return StepResult.NotFound;
        }

        var now = Now;
        step.DeletedUtc = now;
        step.UpdatedUtc = now;
        db.Entry(step).Property(s => s.RowVersion).OriginalValue = rowVersion;
        jobs.Enqueue(new PurgeDeletedStepJob(step.Id), now + UndoWindow);
        Raise(access, new StepDeleted(access.Guide.Id, step.Id));
        var result = await SaveAsync(access, step, imageChanged: step.ImageBlobKey is not null, cancellationToken);
        if (result.Outcome == StepOutcome.Saved)
        {
            logger.LogInformation("Step {StepId} of guide {GuideId} deleted by {UserId}.", step.Id, access.Guide.Id, access.UserId);
        }

        return result;
    }

    /// <summary>EDT-02: undoes <see cref="DeleteAsync"/>: the step returns to where it was.</summary>
    public async Task<StepResult> RestoreAsync(GuideAccess access, Guid stepId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var step = await db.Steps.IgnoreQueryFilters().SingleOrDefaultAsync(s => s.Id == stepId && s.GuideId == access.Guide.Id, cancellationToken);
        if (step is null || step.DeletedUtc < Now - UndoWindow)
        {
            return StepResult.NotFound;
        }

        if (step.DeletedUtc is null)
        {
            // Already restored (a retried request): report the current state.
            return new StepResult(StepOutcome.Saved, Step: step, GuideRowVersion: access.Guide.RowVersion, Order: await OrderAsync(access.Guide.Id, cancellationToken));
        }

        if (await CheckRoomAsync(access, cancellationToken) is { } full)
        {
            return full;
        }

        // Steps keep their sort order when one is deleted, so the restored step goes back before the step that is now
        // in its place, or exactly into its gap if nothing moved.
        step.DeletedUtc = null;
        step.UpdatedUtc = Now;
        var shift = step.SortOrder;
        Raise(access, new StepRestored(access.Guide.Id, step.Id));
        var result = await SaveInTransactionAsync(
            access,
            async ct => await db.Steps.Where(s => s.GuideId == step.GuideId && s.Id != step.Id && s.SortOrder >= shift)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.SortOrder, s => s.SortOrder + 1), ct),
            step,
            imageChanged: step.ImageBlobKey is not null,
            cancellationToken);
        if (result.Outcome == StepOutcome.Saved)
        {
            logger.LogInformation("Step {StepId} of guide {GuideId} restored by {UserId}.", step.Id, access.Guide.Id, access.UserId);
        }

        return result;
    }

    /// <summary>
    /// EDT-02: puts the steps in the order given. <paramref name="stepIds"/> must name every step of the guide once;
    /// if someone else added or deleted a step in the meantime the order is refused as a conflict.
    /// </summary>
    public async Task<StepResult> ReorderAsync(GuideAccess access, IReadOnlyList<Guid> stepIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(stepIds);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        if (stepIds.Count > Guide.MaxSteps || stepIds.Distinct().Count() != stepIds.Count)
        {
            return StepResult.Invalid(l["List every step of the guide exactly once."]);
        }

        var current = await db.Steps.Where(s => s.GuideId == access.Guide.Id).Select(s => s.Id).ToListAsync(cancellationToken);
        if (current.Count != stepIds.Count || !current.ToHashSet().SetEquals(stepIds))
        {
            return StepResult.Conflict(l["Steps were added or deleted in the meantime."]);
        }

        // One statement: each step takes its index in the list (only rows that move are written).
        var json = System.Text.Json.JsonSerializer.Serialize(stepIds);
        var guideId = access.Guide.Id;
        Raise(access, new StepsReordered(guideId));
        return await SaveInTransactionAsync(
            access,
            ct => db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE s SET s.[SortOrder] = CAST(j.[key] AS int)
                FROM [Steps] AS s
                JOIN OPENJSON({json}) AS j ON s.[Id] = CAST(j.[value] AS uniqueidentifier)
                WHERE s.[GuideId] = {guideId} AND s.[DeletedUtc] IS NULL AND s.[SortOrder] <> CAST(j.[key] AS int)
                """,
                ct),
            step: null,
            imageChanged: true,
            cancellationToken);
    }

    /// <summary>
    /// EDT-03: gives a step a new image (uploaded or pasted). The image is validated and re-encoded on the server; the
    /// layers are reset because they belonged to the previous image.
    /// </summary>
    public async Task<StepResult> SetImageAsync(GuideAccess access, Guid stepId, Stream image, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(image);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var step = await FindAsync(access, stepId, cancellationToken);
        if (step is null)
        {
            return StepResult.NotFound;
        }

        if (step.Kind != StepKind.Step)
        {
            return StepResult.Invalid(l["Only a step can have an image."]);
        }

        ProcessedImage processed;
        try
        {
            processed = await images.ProcessAsync(image, RecordingService.ScreenshotOptions, cancellationToken);
        }
        catch (InvalidImageException ex)
        {
            return StepResult.Invalid(ex.Message);
        }

        // ADR 0027: stored by content. The previous image, and this one if the save fails, are left to the storage
        // clean-up, which deletes a file only once no step (or copy of one) has shown it for a while. EDT-06 (ADR 0056):
        // the answer carries a token that brings the previous image back, for an undo.
        var undo = imageTokens.Seal(step);
        step.ImageBlobKey = await content.StoreAsync(processed.Data, "webp", cancellationToken);
        step.ImageWidth = processed.Width;
        step.ImageHeight = processed.Height;
        step.ImageFlattenedUtc = null;
        step.FlattenDueUtc = null;
        step.OriginalBlobKey = null;

        // PRV-03 (ADR 0042): the new image is checked before it is saved, like a recorded one.
        var redaction = await redactions.ForWorkspaceAsync(access.Guide.WorkspaceId, cancellationToken);
        var found = await redactions.DetectAsync(processed.Data, processed.Width, processed.Height, redaction, cancellationToken);
        step.ViewJson = found.Count == 0 ? null : (StepView.Default with { Redactions = found }).Normalize(processed.Width, processed.Height).ToJson();
        await ScheduleFlattenAsync(access, step, cancellationToken);
        step.UpdatedUtc = Now;
        db.Entry(step).Property(s => s.RowVersion).OriginalValue = rowVersion;
        Raise(access, new StepEdited(access.Guide.Id, step.Id, [StepFields.Image, StepFields.Layers]));
        return WithUndo(await SaveAsync(access, step, imageChanged: true, cancellationToken), undo);
    }

    /// <summary>
    /// EDT-10: takes the screenshot off a step; its text stays. The file is kept while any step, deleted or not, still
    /// shows it (ADR 0027). EDT-06 (ADR 0056): the answer carries a token that brings it back for
    /// <see cref="UndoWindow"/> (<see cref="RestoreImageAsync"/>); after that, the version history (EDT-12) does.
    /// </summary>
    public async Task<StepResult> RemoveImageAsync(GuideAccess access, Guid stepId, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var step = await FindAsync(access, stepId, cancellationToken);
        if (step is null)
        {
            return StepResult.NotFound;
        }

        if (step.ImageBlobKey is null)
        {
            return StepResult.Invalid(l["This step has no image."]);
        }

        var undo = imageTokens.Seal(step);
        step.ImageBlobKey = null;
        step.ImageWidth = null;
        step.ImageHeight = null;
        step.ViewJson = null;
        step.OriginalBlobKey = null;
        step.ImageFlattenedUtc = null;
        step.FlattenDueUtc = null;
        step.UpdatedUtc = Now;
        db.Entry(step).Property(s => s.RowVersion).OriginalValue = rowVersion;
        Raise(access, new StepEdited(access.Guide.Id, step.Id, [StepFields.Image, StepFields.Layers]));
        return WithUndo(await SaveAsync(access, step, imageChanged: true, cancellationToken), undo);
    }

    /// <summary>
    /// EDT-06 (ADR 0056, amended 2026-12-09): the undo of replacing or removing a step's screenshot. The step gets back
    /// the screenshot a token from <see cref="SetImageAsync"/>, <see cref="RemoveImageAsync"/> or an earlier call of
    /// this method keeps (<see cref="StepImageTokens"/>), with its layers; the answer carries a token for the screenshot
    /// it replaced, for a redo. The server checks the token was made for this step, less than <see cref="UndoWindow"/>
    /// ago, and that the file is still stored.
    /// </summary>
    /// <remarks>
    /// PRV-07 (ADR 0043): a screenshot that was flattened comes back flattened, without its original. One whose blurs
    /// were still in review comes back in review until the time it had (a full review time if it had none); if that
    /// time has passed, its blurs are drawn in at once. One that blurs were drawn into elsewhere in the guide since (a
    /// version marks it redacted) does not come back.
    /// </remarks>
    public async Task<StepResult> RestoreImageAsync(GuideAccess access, Guid stepId, string? token, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var step = await FindAsync(access, stepId, cancellationToken);
        if (step is null)
        {
            return StepResult.NotFound;
        }

        if (step.Kind != StepKind.Step)
        {
            return StepResult.Invalid(l["Only a step can have an image."]);
        }

        if (imageTokens.Open(token, access.Guide.Id, stepId) is not { } image
            || await db.GuideVersionImages.AnyAsync(i => i.GuideId == access.Guide.Id && i.BlobKey == image.Key && i.Redacted, cancellationToken)
            || !await blobs.ExistsAsync(image.Key, cancellationToken))
        {
            return StepResult.Invalid(l["That screenshot can no longer be brought back. The version history keeps older ones."]);
        }

        var undo = imageTokens.Seal(step);
        var now = Now;
        step.ImageBlobKey = image.Key;
        step.ImageWidth = image.Width;
        step.ImageHeight = image.Height;
        step.ViewJson = image.ViewJson;
        step.OriginalBlobKey = null;
        step.ImageFlattenedUtc = image.FlattenedUtc;
        step.FlattenDueUtc = image.FlattenDueUtc;
        await ScheduleFlattenAsync(access, step, cancellationToken);
        if (step.FlattenDueUtc <= now)
        {
            // Its review time has passed: what is blurred is drawn in, as it would have been on the step.
            jobs.Enqueue(new FlattenRedactionsJob(access.Guide.Id));
        }

        step.UpdatedUtc = now;
        db.Entry(step).Property(s => s.RowVersion).OriginalValue = rowVersion;
        Raise(access, new StepEdited(access.Guide.Id, step.Id, [StepFields.Image, StepFields.Layers]));
        return WithUndo(await SaveAsync(access, step, imageChanged: true, cancellationToken), undo);
    }

    private static StepResult WithUndo(StepResult result, string? undo) =>
        result.Outcome == StepOutcome.Saved ? result with { ImageUndo = undo } : result;

    /// <summary>
    /// EDT-09: merges a step with the step right after it into one step with both texts, the first's before the
    /// second's. When only one of them has a screenshot, the merged step has it; when both have one,
    /// <paramref name="keepImage"/> says whose it keeps. The first step stays, unless both have a screenshot and the
    /// next step's is kept: then the next step stays (with its screenshot as it is, and its comments). The other step
    /// is deleted, so <see cref="RestoreAsync"/> brings it back, text and screenshot, for <see cref="UndoWindow"/>.
    /// Both row versions are checked, so nothing someone else changed in the meantime is merged unseen. The answer's
    /// step is the one that stays.
    /// </summary>
    public async Task<StepResult> MergeAsync(
        GuideAccess access, Guid stepId, byte[] rowVersion, byte[] nextRowVersion, MergeImage keepImage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        if (!Enum.IsDefined(keepImage))
        {
            return StepResult.Invalid(l["Choose which screenshot to keep."]);
        }

        var order = await db.Steps.Where(s => s.GuideId == access.Guide.Id)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedUtc)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
        var index = order.IndexOf(stepId);
        if (index < 0)
        {
            return StepResult.NotFound;
        }

        if (index == order.Count - 1)
        {
            return StepResult.Invalid(l["There is no step after this one to merge with."]);
        }

        var step = await FindAsync(access, stepId, cancellationToken);
        var next = await FindAsync(access, order[index + 1], cancellationToken);
        if (step is null || next is null)
        {
            return StepResult.NotFound;
        }

        if (step.Kind != StepKind.Step || next.Kind != StepKind.Step)
        {
            return StepResult.Invalid(l["Only two steps next to each other can be merged."]);
        }

        if (ValidateInstruction(step.InstructionHtml + next.InstructionHtml, out var text, callouts: true) is { } error)
        {
            return StepResult.Invalid(error);
        }

        // When both have a screenshot and the next step's is kept, the next step stays; otherwise the first does.
        var keepNext = step.ImageBlobKey is not null && next.ImageBlobKey is not null && keepImage == MergeImage.Next;
        var (kept, gone) = keepNext ? (next, step) : (step, next);
        List<string> fields = [StepFields.Text];
        if (step.ImageBlobKey is null && next.ImageBlobKey is not null)
        {
            // The second step keeps its own copy of these, for when it is restored (ADR 0027: images are shared by key).
            step.ImageBlobKey = next.ImageBlobKey;
            step.ImageWidth = next.ImageWidth;
            step.ImageHeight = next.ImageHeight;
            step.ViewJson = next.ViewJson;
            step.OriginalBlobKey = next.OriginalBlobKey;
            step.ImageFlattenedUtc = next.ImageFlattenedUtc;
            step.FlattenDueUtc = next.FlattenDueUtc;
            fields.Add(StepFields.Image);
            fields.Add(StepFields.Layers);
        }

        var now = Now;
        kept.InstructionHtml = text.Html;
        kept.InstructionText = text.Text;
        kept.NeedsReview = step.NeedsReview || next.NeedsReview;
        kept.UpdatedUtc = now;
        gone.DeletedUtc = now;
        gone.UpdatedUtc = now;
        db.Entry(step).Property(s => s.RowVersion).OriginalValue = rowVersion;
        db.Entry(next).Property(s => s.RowVersion).OriginalValue = nextRowVersion;
        jobs.Enqueue(new PurgeDeletedStepJob(gone.Id), now + UndoWindow);
        Raise(access, new StepEdited(access.Guide.Id, kept.Id, fields));
        Raise(access, new StepDeleted(access.Guide.Id, gone.Id));
        var result = await SaveAsync(access, kept, imageChanged: true, cancellationToken);
        if (result.Outcome == StepOutcome.Saved)
        {
            logger.LogInformation("Step {GoneId} of guide {GuideId} merged into step {StepId} by {UserId}.", gone.Id, access.Guide.Id, kept.Id, access.UserId);
        }

        return result;
    }

    /// <summary>
    /// EDT-11: copies rows (steps, headings and callouts) of another guide the person can read, in the same workspace,
    /// after <paramref name="afterStepId"/> (first when null); all of them when <paramref name="stepIds"/> is null. A
    /// screenshot comes with its highlight, crop and annotations. Whatever was blurred in it is drawn into the copy
    /// (PRV-02, ADR 0043): the copy's editors may not be the original's, and must not be able to uncover it. The rows
    /// are copied as the person reads them (COL-04, ADR 0058): someone who cannot edit a guide in a folder that requires
    /// approvals copies its published version, never its draft. Each copy remembers the guide and row it came from
    /// (ADR 0077).
    /// </summary>
    public async Task<StepResult> InsertFromGuideAsync(GuideAccess access, Guid sourceGuideId, IReadOnlyCollection<Guid>? stepIds, Guid? afterStepId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return StepResult.Invalid(l["You cannot edit this guide."]);
        }

        var source = await permissions.FindGuideAsync(sourceGuideId, access.UserId, cancellationToken);
        if (source is null || source.Guide.WorkspaceId != access.Guide.WorkspaceId || source.Guide.Id == access.Guide.Id)
        {
            // SEC-15: a guide the person cannot read, or of another workspace, is not found.
            return StepResult.NotFound;
        }

        if (await readers.ReadAsync(source.Guide, source.CanEdit, cancellationToken) is not { } readable)
        {
            // Nothing of it is published for this person yet: it does not exist for them.
            return StepResult.NotFound;
        }

        var rows = readable.Rows.ToList();
        if (stepIds is not null)
        {
            var wanted = stepIds.ToHashSet();
            rows = [.. rows.Where(r => wanted.Contains(r.Id))];
        }

        if (rows.Count == 0)
        {
            return StepResult.Invalid(l["Choose at least one step to insert."]);
        }

        if (rows.Count > MaxCopiedRows)
        {
            return StepResult.Invalid(l["Insert at most {0} steps at a time.", MaxCopiedRows]);
        }

        if (await db.Steps.CountAsync(s => s.GuideId == access.Guide.Id, cancellationToken) + rows.Count > Guide.MaxSteps)
        {
            return StepResult.Invalid(l["A guide can have at most {0} steps.", Guide.MaxSteps]);
        }

        var at = 0;
        if (afterStepId is { } after)
        {
            if (await db.Steps.Where(s => s.Id == after && s.GuideId == access.Guide.Id).Select(s => (int?)s.SortOrder).SingleOrDefaultAsync(cancellationToken) is not { } anchor)
            {
                return StepResult.Conflict(l["The step to add after was deleted in the meantime."]);
            }

            at = anchor + 1;
        }

        var now = Now;
        var copies = new List<Step>(rows.Count);
        foreach (var row in rows)
        {
            var copy = new Step
            {
                GuideId = access.Guide.Id,
                SortOrder = at + copies.Count,
                Kind = row.Kind,
                CalloutStyle = row.CalloutStyle,
                ActionType = row.ActionType,
                InstructionHtml = row.InstructionHtml,
                InstructionText = row.InstructionText,
                TargetJson = row.TargetJson,
                PageUrl = row.PageUrl,
                PageTitle = row.PageTitle,
                TypedValue = row.TypedValue,
                NeedsReview = row.NeedsReview,
                SourceGuideId = source.Guide.Id,
                SourceStepId = row.Id,
                CreatedUtc = now,
                UpdatedUtc = now,
            };
            if (row.Kind == StepKind.Step && await CopyImageAsync(row, cancellationToken) is { } image)
            {
                copy.ImageBlobKey = image.Key;
                copy.ImageWidth = image.Width;
                copy.ImageHeight = image.Height;
                copy.ViewJson = image.ViewJson;
            }

            copies.Add(copy);
            db.Steps.Add(copy);
            Raise(access, new StepAdded(access.Guide.Id, copy.Id));
        }

        var shift = copies.Count;
        var guideId = access.Guide.Id;
        var ids = copies.Select(c => c.Id).ToList();
        var result = await SaveInTransactionAsync(
            access,
            async ct => await db.Steps.Where(s => s.GuideId == guideId && s.SortOrder >= at && !ids.Contains(s.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.SortOrder, s => s.SortOrder + shift), ct),
            copies[0],
            imageChanged: copies.Any(c => c.ImageBlobKey is not null),
            cancellationToken);
        if (result.Outcome == StepOutcome.Saved)
        {
            logger.LogInformation("{Count} rows of guide {SourceId} copied into guide {GuideId} by {UserId}.", copies.Count, source.Guide.Id, guideId, access.UserId);
        }

        return result with { Added = copies };
    }

    /// <summary>
    /// EDT-11: the screenshot a copy gets: what is blurred drawn in, as a file of its own, and no original
    /// (<see cref="GuideMediaService.BakeAsync"/>). The copy's layers are the highlight, crop and annotations.
    /// </summary>
    private async Task<(string Key, int Width, int Height, string? ViewJson)?> CopyImageAsync(Step row, CancellationToken cancellationToken) =>
        await media.BakeAsync(row, content, cancellationToken) is { } baked ? (baked.Key, baked.Width, baked.Height, baked.ViewJson) : null;

    /// <summary>
    /// PRV-07 (ADR 0043): a screenshot with something blurred is reviewed until the workspace's review time has passed
    /// (counted from the first blur since it was last flattened), then flattened, unless someone finishes the review or
    /// publishes the guide first.
    /// </summary>
    private async Task ScheduleFlattenAsync(GuideAccess access, Step step, CancellationToken cancellationToken)
    {
        if (step.FlattenDueUtc is not null || !StepView.Parse(step.ViewJson).BlurredRegions.Any())
        {
            return;
        }

        var days = await db.Workspaces.AsNoTracking().Where(w => w.Id == access.Guide.WorkspaceId)
            .Select(w => w.RedactionReviewDays)
            .SingleAsync(cancellationToken);
        step.FlattenDueUtc = Now.AddDays(days);
    }

    /// <summary>Stages an event about this guide, by the person editing it (ADR 0022). Saved with the step change or not at all.</summary>
    private void Raise(GuideAccess access, DomainEvent domainEvent) =>
        events.Raise(domainEvent with { WorkspaceId = access.Guide.WorkspaceId, ActorUserId = access.UserId });

    /// <summary>The rows of a guide in order, with their numbers (steps only, GEN-06) and row versions.</summary>
    public async Task<IReadOnlyList<StepPosition>> OrderAsync(Guid guideId, CancellationToken cancellationToken)
    {
        var rows = await db.Steps.AsNoTracking()
            .Where(s => s.GuideId == guideId)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedUtc).ThenBy(s => s.Id)
            .Select(s => new { s.Id, s.RowVersion, s.Kind })
            .ToListAsync(cancellationToken);
        var numbers = StepNumbers.Of(rows.Select(r => r.Kind));
        return [.. rows.Select((r, i) => new StepPosition(r.Id, numbers[i], r.RowVersion))];
    }

    private Task<Step?> FindAsync(GuideAccess access, Guid stepId, CancellationToken cancellationToken) =>
        db.Steps.SingleOrDefaultAsync(s => s.Id == stepId && s.GuideId == access.Guide.Id, cancellationToken);

    private async Task<StepResult?> CheckRoomAsync(GuideAccess access, CancellationToken cancellationToken) =>
        await db.Steps.CountAsync(s => s.GuideId == access.Guide.Id, cancellationToken) >= Guide.MaxSteps
            ? StepResult.Invalid(l["A guide can have at most {0} steps.", Guide.MaxSteps])
            : null;

    /// <summary>Makes room at <paramref name="step"/>'s sort order and adds it there.</summary>
    private Task<StepResult> InsertAtAsync(GuideAccess access, Step step, bool imageChanged, CancellationToken cancellationToken)
    {
        db.Steps.Add(step);
        var at = step.SortOrder;
        return SaveInTransactionAsync(
            access,
            async ct => await db.Steps.Where(s => s.GuideId == step.GuideId && s.SortOrder >= at)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.SortOrder, s => s.SortOrder + 1), ct),
            step,
            imageChanged,
            cancellationToken);
    }

    private Task<StepResult> SaveAsync(GuideAccess access, Step step, bool imageChanged, CancellationToken cancellationToken) =>
        SaveInTransactionAsync(access, before: null, step, imageChanged, cancellationToken);

    /// <summary>
    /// Runs <paramref name="before"/>, saves the tracked changes and touches the guide in one transaction (retried as
    /// a whole on transient errors). Queues re-rendering of the guide's images when they may have changed (GEN-07).
    /// </summary>
    private async Task<StepResult> SaveInTransactionAsync(
        GuideAccess access,
        Func<CancellationToken, Task<int>>? before,
        Step? step,
        bool imageChanged,
        CancellationToken cancellationToken)
    {
        var guide = access.Guide;

        // EDT-12 (ADR 0057): a guide without versions keeps how it was before this first change.
        await baseline.EnsureAsync(guide.Id, cancellationToken);
        var render = imageChanged ? jobs.Enqueue(new RenderStepImagesJob(guide.Id), workspaceId: guide.WorkspaceId) : null;
        var now = Now;
        byte[] guideRowVersion;
        try
        {
            guideRowVersion = await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                if (before is not null)
                {
                    await before(ct);
                }

                await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                // OUTPUT ... INTO: Guides has a trigger (NFR-03, ADR 0070), and SQL Server refuses a plain OUTPUT clause there.
                var touched = await db.Database
                    .SqlQuery<byte[]>($"""
                        DECLARE @touched TABLE ([Value] binary(8));
                        UPDATE [Guides] SET [UpdatedUtc] = {now} OUTPUT inserted.[RowVersion] INTO @touched WHERE [Id] = {guide.Id};
                        SELECT [Value] FROM @touched;
                        """)
                    .ToListAsync(ct);
                await transaction.CommitAsync(ct);
                return touched.Single();
            }, cancellationToken);
            db.ChangeTracker.AcceptAllChanges();
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return StepResult.Conflict(l["Someone else changed this step in the meantime."]);
        }
        finally
        {
            if (render is not null)
            {
                db.Entry(render).State = EntityState.Detached;
            }
        }

        // Keep the tracked guide in step with the row, so later saves in this request do not see a false conflict.
        var entry = db.Entry(guide);
        entry.Property(g => g.UpdatedUtc).CurrentValue = now;
        entry.Property(g => g.UpdatedUtc).OriginalValue = now;
        entry.Property(g => g.RowVersion).CurrentValue = guideRowVersion;
        entry.Property(g => g.RowVersion).OriginalValue = guideRowVersion;
        return new StepResult(StepOutcome.Saved, Step: step, GuideRowVersion: guideRowVersion, Order: await OrderAsync(guide.Id, cancellationToken));
    }

    /// <summary>
    /// GEN-06: a section heading's title from the HTML a client sends: its text on one line, stored as one escaped
    /// paragraph like generated text. Formatting is dropped, because a heading has none.
    /// </summary>
    private string? ValidateSectionTitle(string html, out RichText title)
    {
        title = RichText.Empty;
        if (html.Length > Step.InstructionMaxLength * 2)
        {
            return l["The section title is too long."];
        }

        var text = string.Join(' ', sanitizer.Sanitize(html).Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return l["Enter a section title."];
        }

        if (text.Length > Step.SectionTitleMaxLength)
        {
            return l["The section title is too long."];
        }

        title = sanitizer.Sanitize(RichTextSanitizer.Paragraph(text));
        return null;
    }

    /// <summary>
    /// A step's or callout's text from the HTML a client sends. A step's text may hold callouts (EDT-07, ADR 0077); a
    /// callout's may not.
    /// </summary>
    private string? ValidateInstruction(string html, out RichText instruction, bool callouts)
    {
        instruction = RichText.Empty;
        if (html.Length > Step.InstructionMaxLength * 2)
        {
            return l["The instruction is too long."];
        }

        instruction = callouts ? sanitizer.SanitizeStep(html) : sanitizer.Sanitize(html);
        return instruction.Text.Length > Step.InstructionMaxLength || instruction.Html.Length > Step.InstructionMaxLength * 2
            ? l["The instruction is too long."].Value
            : null;
    }
}

/// <summary>EDT-09: whose screenshot a merged step keeps when both steps have one.</summary>
public enum MergeImage
{
    /// <summary>The first step's (the step the merge was asked for).</summary>
    This = 0,

    /// <summary>The next step's.</summary>
    Next = 1,
}

/// <summary>
/// EDT-02: removes a deleted step once it can no longer be restored. Its image and renditions may be shared with
/// copies of the step (ADR 0027 and 0028); the storage clean-up deletes them once nothing shows them any more.
/// </summary>
public sealed record PurgeDeletedStepJob(Guid StepId) : IJobPayload
{
    public static string JobType => "guide.purge-deleted-step";
}

internal sealed class PurgeDeletedStepJobHandler(NabuDbContext db, TimeProvider time, ILogger<PurgeDeletedStepJobHandler> logger)
    : IJobHandler<PurgeDeletedStepJob>
{
    public async Task HandleAsync(PurgeDeletedStepJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var cutoff = time.GetUtcNow().UtcDateTime - StepService.UndoWindow;

        // Not restored, and not deleted again later (that delete queued its own job).
        var purged = await db.Steps.IgnoreQueryFilters()
            .Where(s => s.Id == payload.StepId && s.DeletedUtc != null && s.DeletedUtc <= cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        if (purged > 0)
        {
            logger.LogInformation("Deleted step {StepId} purged.", payload.StepId);
        }
    }
}
