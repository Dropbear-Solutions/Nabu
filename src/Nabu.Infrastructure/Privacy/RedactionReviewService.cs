using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Privacy;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Privacy;

/// <summary>What flattening one step's image did.</summary>
public enum FlattenOutcome
{
    /// <summary>Its blurs and redactions are now part of the image.</summary>
    Flattened,

    /// <summary>Nothing was blurred any more (or the step has no image): the review simply ended.</summary>
    NothingToFlatten,

    /// <summary>Someone changed the step while it was being flattened, again and again; it stays due.</summary>
    Changed,

    /// <summary>The step no longer exists, or its stored image is missing (logged).</summary>
    Missing,
}

/// <summary>
/// ADR 0075 (Review all): a screenshot with regions the detectors found that nobody has kept or removed yet, with what
/// a reviewer needs to decide on all of them in one list. <see cref="Regions"/> are all its detected regions, in the
/// order (and so with the numbers) the image editor shows them; the kept ones can still be removed.
/// </summary>
public sealed record AwaitingReview(
    Guid GuideId,
    string GuideTitle,
    Guid StepId,
    int? Number,
    string Instruction,
    int ImageWidth,
    int ImageHeight,
    byte[] RowVersion,
    DateTime? DueUtc,
    IReadOnlyList<Redaction> Regions)
{
    public int Pending => Regions.Count(r => !r.Kept);
}

/// <summary>
/// PRV-07 (ADR 0043): the end of a screenshot's redaction review. Until then everything blurred in it, by a person or
/// by the detectors, is a layer over the original: blurred in every image served, editors' included, but an editor can
/// still move or remove it, and the server renders the image again from the original. The review ends when someone
/// finishes it, when the guide is published, or when the workspace's review time has passed. The image is then
/// flattened: its blurs and redactions are drawn into a new stored image, and the layers go. A workspace that keeps
/// originals for its Owners and Admins keeps the screenshot as it was in <see cref="Step.OriginalBlobKey"/>; one that
/// keeps none lets it go, and the storage clean-up deletes it once no step shows it.
/// </summary>
public sealed partial class RedactionReviewService(
    NabuDbContext db,
    IBlobStore blobs,
    ContentStore content,
    IStepImageRenderer renderer,
    IJobQueue jobs,
    IDomainEvents events,
    TimeProvider time,
    ILogger<RedactionReviewService> logger)
{
    /// <summary>ADR 0075: the most screenshots Review all lists at once; deciding on them brings the next ones.</summary>
    public const int MaxAwaitingListed = 50;

    /// <summary>
    /// How a stored view (<see cref="StepView.ToJson"/>) writes a detected region nobody has reviewed: a cheap first
    /// filter in the database, checked properly once the view is read.
    /// </summary>
    internal const string PendingMarker = "\"kept\":false";

    /// <summary>How many times a flatten is tried again when someone changes the step at the same moment.</summary>
    private const int Attempts = 3;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Ends the review of every screenshot of a guide (Finish review): each one with something blurred is due at once,
    /// and a job flattens them. The due times are set at once and the job is staged in the caller's unit of work, so
    /// call it inside the caller's transaction. Returns how many steps are due.
    /// </summary>
    public async Task<int> EndReviewAsync(Guid guideId, CancellationToken cancellationToken)
    {
        var due = await InReviewAsync(guideId, cancellationToken);
        if (due.Count > 0)
        {
            var now = Now;
            await db.Steps.Where(s => due.Contains(s.Id)).ExecuteUpdateAsync(set => set.SetProperty(s => s.FlattenDueUtc, now), cancellationToken);
            jobs.Enqueue(new FlattenRedactionsJob(guideId));
        }

        return due.Count;
    }

    /// <summary>
    /// Finish review, by someone who can edit the guide: <see cref="EndReviewAsync"/>, audited
    /// (<c>redaction.review_finished</c>) when there was something to flatten. Returns how many steps are due.
    /// </summary>
    public Task<int> FinishReviewAsync(Guid guideId, string guideTitle, Guid workspaceId, Guid actorUserId, CancellationToken cancellationToken) =>
        db.InTransactionAsync(
            async ct =>
            {
                var count = await EndReviewAsync(guideId, ct);
                if (count > 0)
                {
                    events.Raise(new RedactionReviewFinished(guideId, guideTitle, count) { WorkspaceId = workspaceId, ActorUserId = actorUserId });
                }

                return count;
            },
            cancellationToken);

    /// <summary>
    /// Queues the flattening of a guide that has just been published: its screenshots' reviews end. Staged in the
    /// caller's unit of work; the job itself finds what is blurred, so a publish never waits for it.
    /// </summary>
    public void EndReviewOnPublish(Guid guideId) => jobs.Enqueue(new FlattenRedactionsJob(guideId, EveryStepInReview: true));

    /// <summary>
    /// ADR 0075 (Review all): the screenshots of a guide, or of every guide of the workspace not in the trash, with
    /// regions the detectors found that nobody has kept or removed yet, guide by guide in the guides' and steps' order;
    /// at most <see cref="MaxAwaitingListed"/>, and whether there are more. Callers check who may see them: someone who
    /// can edit the guide, or the workspace's Owners and Admins for all of them.
    /// </summary>
    public async Task<(IReadOnlyList<AwaitingReview> Steps, bool More)> AwaitingReviewAsync(Guid workspaceId, Guid? guideId, CancellationToken cancellationToken)
    {
        var candidates = from s in db.Steps.AsNoTracking()
                         join g in db.Guides.AsNoTracking() on s.GuideId equals g.Id
                         where g.WorkspaceId == workspaceId && g.DeletedUtc == null
                               && s.ImageBlobKey != null && s.ImageWidth != null && s.ImageHeight != null
                               && s.ViewJson != null && s.ViewJson.Contains(PendingMarker)
                         select new { s.Id, s.GuideId, g.Title, s.SortOrder, s.CreatedUtc, s.InstructionText, s.ImageWidth, s.ImageHeight, s.RowVersion, s.FlattenDueUtc, s.ViewJson };
        if (guideId is { } only)
        {
            candidates = candidates.Where(c => c.GuideId == only);
        }

        var rows = await candidates
            .OrderBy(c => c.Title).ThenBy(c => c.GuideId).ThenBy(c => c.SortOrder).ThenBy(c => c.CreatedUtc).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);
        var awaiting = rows
            .Select(r => (Row: r, View: StepView.Parse(r.ViewJson)))
            .Where(x => x.View.PendingRedactions > 0)
            .Take(MaxAwaitingListed + 1)
            .ToList();

        // Steps are numbered as everywhere else (GEN-06): through each guide, sections and callouts unnumbered.
        var guideIds = awaiting.Select(x => x.Row.GuideId).Distinct().ToList();
        var order = await db.Steps.AsNoTracking()
            .Where(s => guideIds.Contains(s.GuideId))
            .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedUtc).ThenBy(s => s.Id)
            .Select(s => new { s.GuideId, s.Id, s.Kind })
            .ToListAsync(cancellationToken);
        var numbers = order.GroupBy(s => s.GuideId)
            .SelectMany(g => g.Zip(StepNumbers.Of(g.Select(s => s.Kind)), (s, number) => (s.Id, Number: number)))
            .ToDictionary(x => x.Id, x => x.Number);

        var listed = awaiting.Take(MaxAwaitingListed).Select(x => new AwaitingReview(
            x.Row.GuideId,
            x.Row.Title,
            x.Row.Id,
            numbers.GetValueOrDefault(x.Row.Id),
            x.Row.InstructionText,
            x.Row.ImageWidth!.Value,
            x.Row.ImageHeight!.Value,
            x.Row.RowVersion,
            x.Row.FlattenDueUtc is { } due ? DateTime.SpecifyKind(due, DateTimeKind.Utc) : null,
            x.View.Redactions)).ToList();
        return (listed, awaiting.Count > MaxAwaitingListed);
    }

    /// <summary>
    /// ADR 0075 (Review all): <paramref name="view"/> with a reviewer's decisions: the regions in <paramref name="keep"/>
    /// kept, those in <paramref name="remove"/> gone, the rest as they were. It is what the image editor sends for the
    /// same decisions, and the step service takes it the same way (<see cref="StepView.WithReviewFrom"/>).
    /// </summary>
    public static StepView Decide(StepView view, IReadOnlySet<Guid> keep, IReadOnlySet<Guid> remove)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(keep);
        ArgumentNullException.ThrowIfNull(remove);
        return view with
        {
            Redactions = [.. view.Redactions.Where(r => !remove.Contains(r.Id)).Select(r => keep.Contains(r.Id) && !r.Kept ? r with { Kept = true } : r)],
        };
    }

    /// <summary>The steps of a guide whose screenshots have something blurred that has not been flattened yet.</summary>
    public async Task<IReadOnlyList<Guid>> InReviewAsync(Guid guideId, CancellationToken cancellationToken)
    {
        var steps = await db.Steps.AsNoTracking()
            .Where(s => s.GuideId == guideId && s.ImageBlobKey != null && s.ViewJson != null)
            .Select(s => new { s.Id, s.ViewJson })
            .ToListAsync(cancellationToken);
        return [.. steps.Where(s => StepView.Parse(s.ViewJson).BlurredRegions.Any()).Select(s => s.Id)];
    }

    /// <summary>
    /// Draws a step's blurs and redactions into a new stored image and removes them as layers. Under
    /// <see cref="OriginalsPolicy.KeepForAdmins"/> the screenshot as it was is kept for the workspace's Owners and
    /// Admins (the first original, if the image was flattened before); under <see cref="OriginalsPolicy.KeepNone"/>
    /// nothing else is kept. A highlight and a crop stay layers. Trashed steps are flattened too: they can be restored.
    /// </summary>
    public async Task<FlattenOutcome> FlattenAsync(Guid stepId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var outcome = await TryFlattenAsync(stepId, cancellationToken);
            if (outcome != FlattenOutcome.Changed)
            {
                return outcome;
            }
        }

        LogStillChanging(stepId);
        return FlattenOutcome.Changed;
    }

    /// <summary>
    /// PRV-07: applies a change of a workspace's originals policy to what it already holds. Keeping none deletes the
    /// originals kept so far (the storage clean-up removes the files) and starts the review clock of screenshots
    /// blurred before reviews ended by themselves, so their originals go too. Keeping them changes nothing at once:
    /// screenshots flattened from then on keep theirs. Staged in the caller's unit of work, except the deletion, which
    /// runs at once: call it inside the caller's transaction. Returns how many originals were deleted.
    /// </summary>
    public async Task<int> ApplyOriginalsPolicyAsync(Guid workspaceId, OriginalsPolicy policy, CancellationToken cancellationToken)
    {
        if (policy != OriginalsPolicy.KeepNone)
        {
            return 0;
        }

        var deleted = await db.Steps.IgnoreQueryFilters()
            .Where(s => s.OriginalBlobKey != null && db.Guides.IgnoreQueryFilters().Any(g => g.Id == s.GuideId && g.WorkspaceId == workspaceId))
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.OriginalBlobKey, (string?)null), cancellationToken);
        jobs.Enqueue(new ScheduleRedactionReviewJob(workspaceId, Guid.Empty), workspaceId: workspaceId);
        return deleted;
    }

    private async Task<FlattenOutcome> TryFlattenAsync(Guid stepId, CancellationToken cancellationToken)
    {
        var step = await db.Steps.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.Id == stepId, cancellationToken);
        if (step is null)
        {
            return FlattenOutcome.Missing;
        }

        var view = StepView.Parse(step.ViewJson);
        if (step is not { ImageBlobKey: { } key, ImageWidth: not null, ImageHeight: not null } || !view.BlurredRegions.Any())
        {
            return await EndAsync(step, FlattenOutcome.NothingToFlatten, cancellationToken);
        }

        ProcessedImage image;
        await using (var original = await blobs.OpenReadAsync(key, cancellationToken))
        {
            if (original is null)
            {
                LogMissing(step.Id, key);
                return await EndAsync(step, FlattenOutcome.Missing, cancellationToken);
            }

            // The editors' image: full size, lossless, every blur and redaction drawn in, no crop or highlight.
            image = await renderer.RenderAsync(original, view.ToEditorBase(), RenditionSizes.Options(RenditionSizes.Editor), cancellationToken);
        }

        var flattened = await content.StoreAsync(image.Data, "webp", cancellationToken);
        var keptOriginal = step.OriginalBlobKey ?? key;
        var layers = view with { Blurs = [], Redactions = [] };
        // GEN-05 (ADR 0033, amended): a suggested crop stays with the layers.
        var json = layers.IsEmpty && layers.Highlight is null && layers.SuggestedCrop is null ? null : layers.ToJson();
        var now = Now;
        var rowVersion = step.RowVersion;

        // Only if nobody changed the step since it was read; the row version changes, so an editor who has it open
        // reloads it before their next change (ADR 0027).
        var updated = await db.InTransactionAsync(
            async ct =>
            {
                var rows = await db.Steps.IgnoreQueryFilters()
                    .Where(s => s.Id == step.Id && s.RowVersion == rowVersion)
                    .ExecuteUpdateAsync(
                        set => set
                            .SetProperty(s => s.ImageBlobKey, flattened)

                            // The policy as it is when the image is written, not when it was read: a workspace that
                            // stopped keeping originals meanwhile (its settings delete those kept) keeps none of this one.
                            .SetProperty(
                                s => s.OriginalBlobKey,
                                s => db.Guides.IgnoreQueryFilters().Where(g => g.Id == s.GuideId)
                                    .Select(g => db.Workspaces.Where(w => w.Id == g.WorkspaceId).Select(w => w.OriginalsPolicy).First())
                                    .First() == OriginalsPolicy.KeepForAdmins ? keptOriginal : null)
                            .SetProperty(s => s.ViewJson, json)
                            .SetProperty(s => s.ImageFlattenedUtc, now)
                            .SetProperty(s => s.FlattenDueUtc, (DateTime?)null),
                        ct);
                if (rows > 0)
                {
                    // EDT-12 (ADR 0057): the screenshot as it was is an original now, in the guide's versions too: they
                    // stop showing it and keeping it, so only the originals policy keeps it.
                    await db.GuideVersionImages
                        .Where(v => v.GuideId == step.GuideId && v.BlobKey == key)
                        .ExecuteUpdateAsync(set => set.SetProperty(v => v.Redacted, true).SetProperty(v => v.KeepsBlob, false), ct);
                }

                return rows;
            },
            cancellationToken);
        return updated > 0 ? FlattenOutcome.Flattened : FlattenOutcome.Changed;
    }

    /// <summary>Ends a review that has nothing (left) to flatten, unless the step changed meanwhile.</summary>
    private async Task<FlattenOutcome> EndAsync(Step step, FlattenOutcome outcome, CancellationToken cancellationToken)
    {
        if (step.FlattenDueUtc is null)
        {
            return outcome;
        }

        var rowVersion = step.RowVersion;
        var updated = await db.Steps.IgnoreQueryFilters()
            .Where(s => s.Id == step.Id && s.RowVersion == rowVersion)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.FlattenDueUtc, (DateTime?)null), cancellationToken);
        return updated > 0 ? outcome : FlattenOutcome.Changed;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The image of step {StepId} ({Key}) is missing from the blob store, so its redactions could not be flattened.")]
    private partial void LogMissing(Guid stepId, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Step {StepId} kept changing while its redactions were being flattened; it is tried again later.")]
    private partial void LogStillChanging(Guid stepId);
}

/// <summary>
/// PRV-07 (ADR 0043): flattens screenshots whose redaction review has ended: those of one guide (Finish review, or
/// all its screenshots in review when it was published) or, with no guide, every step whose review time has passed,
/// a batch at a time.
/// </summary>
public sealed record FlattenRedactionsJob(Guid? GuideId, bool EveryStepInReview = false) : IJobPayload
{
    public static string JobType => "redaction.flatten";

    public static int MaxAttempts => 3;

    /// <summary>The most steps one run flattens; the job queues itself again for the rest.</summary>
    public const int BatchSize = 25;
}

internal sealed partial class FlattenRedactionsJobHandler(
    NabuDbContext db,
    RedactionReviewService reviews,
    IJobQueue jobs,
    TimeProvider time,
    ILogger<FlattenRedactionsJobHandler> logger) : IJobHandler<FlattenRedactionsJob>
{
    public async Task HandleAsync(FlattenRedactionsJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        IReadOnlyList<Guid> batch;
        if (payload is { GuideId: { } guideId, EveryStepInReview: true })
        {
            batch = await reviews.InReviewAsync(guideId, cancellationToken);
        }
        else
        {
            var now = time.GetUtcNow().UtcDateTime;
            var due = db.Steps.IgnoreQueryFilters().AsNoTracking().Where(s => s.FlattenDueUtc <= now);
            if (payload.GuideId is { } only)
            {
                due = due.Where(s => s.GuideId == only);
            }

            batch = await due.OrderBy(s => s.FlattenDueUtc).ThenBy(s => s.Id).Select(s => s.Id).Take(FlattenRedactionsJob.BatchSize).ToListAsync(cancellationToken);
        }

        var flattened = 0;
        var done = 0;
        foreach (var stepId in batch)
        {
            try
            {
                var outcome = await reviews.FlattenAsync(stepId, cancellationToken);
                done += outcome == FlattenOutcome.Changed ? 0 : 1;
                flattened += outcome == FlattenOutcome.Flattened ? 1 : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One unreadable screenshot must not hold up the others; it stays due and is tried again next hour.
                LogFailed(ex, stepId);
            }
        }

        // More may be due: go on, unless nothing could be done this time (then the hourly task tries again later).
        if (!payload.EveryStepInReview && batch.Count == FlattenRedactionsJob.BatchSize && done > 0)
        {
            jobs.Enqueue(payload);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (flattened > 0)
        {
            LogFlattened(flattened);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Flattened the blurs and redactions of {Count} screenshots whose review had ended.")]
    private partial void LogFlattened(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The redactions of step {StepId} could not be flattened; it is tried again later.")]
    private partial void LogFailed(Exception exception, Guid stepId);
}

/// <summary>
/// PRV-07 (ADR 0043): after a workspace stops keeping originals, starts the review clock of its screenshots that have
/// something blurred and no review end yet (blurred before reviews ended by themselves), a batch at a time, so their
/// originals are not kept either.
/// </summary>
public sealed record ScheduleRedactionReviewJob(Guid WorkspaceId, Guid After) : IJobPayload
{
    public static string JobType => "redaction.schedule-review";

    public const int BatchSize = 500;
}

internal sealed class ScheduleRedactionReviewJobHandler(NabuDbContext db, IJobQueue jobs, TimeProvider time) : IJobHandler<ScheduleRedactionReviewJob>
{
    public async Task HandleAsync(ScheduleRedactionReviewJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var days = await db.Workspaces.AsNoTracking().Where(w => w.Id == payload.WorkspaceId).Select(w => (int?)w.RedactionReviewDays).SingleOrDefaultAsync(cancellationToken);
        if (days is null)
        {
            return;
        }

        // Ordered by ID as the database orders them, so the cursor never skips a step.
        var batch = await db.Database
            .SqlQuery<UnscheduledStep>($"""
                SELECT TOP ({ScheduleRedactionReviewJob.BatchSize}) s.[Id], s.[ViewJson]
                FROM [Steps] AS s
                INNER JOIN [Guides] AS g ON g.[Id] = s.[GuideId]
                WHERE g.[WorkspaceId] = {payload.WorkspaceId} AND s.[Id] > {payload.After}
                    AND s.[ImageBlobKey] IS NOT NULL AND s.[ViewJson] IS NOT NULL AND s.[FlattenDueUtc] IS NULL
                ORDER BY s.[Id]
                """)
            .ToListAsync(cancellationToken);
        var due = time.GetUtcNow().UtcDateTime.AddDays(days.Value);
        var blurred = batch.Where(s => StepView.Parse(s.ViewJson).BlurredRegions.Any()).Select(s => s.Id).ToList();
        if (blurred.Count > 0)
        {
            await db.Steps.IgnoreQueryFilters()
                .Where(s => blurred.Contains(s.Id) && s.FlattenDueUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.FlattenDueUtc, due), cancellationToken);
        }

        if (batch.Count == ScheduleRedactionReviewJob.BatchSize)
        {
            jobs.Enqueue(payload with { After = batch[^1].Id }, workspaceId: payload.WorkspaceId);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed record UnscheduledStep(Guid Id, string? ViewJson);
}

/// <summary>PRV-07 (ADR 0043): every hour, queues the flattening of screenshots whose review time has passed.</summary>
public sealed class RedactionReviewTask(NabuDbContext db, IJobQueue jobs, TimeProvider time) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (!await db.Steps.IgnoreQueryFilters().AnyAsync(s => s.FlattenDueUtc <= now, cancellationToken)
            || await db.Jobs.AnyAsync(j => j.Type == FlattenRedactionsJob.JobType && (j.Status == JobStatus.Pending || j.Status == JobStatus.Running), cancellationToken))
        {
            return;
        }

        jobs.Enqueue(new FlattenRedactionsJob(null));
        await db.SaveChangesAsync(cancellationToken);
    }
}
