using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Recordings;

namespace Nabu.Infrastructure.Guides;

/// <summary>A version as the history lists it.</summary>
public sealed record VersionSummary(
    int Number,
    GuideVersionKind Kind,
    string? Name,
    Guid? AuthorId,
    string? AuthorName,
    DateTime CreatedUtc,
    string Title,
    int StepCount,
    int? RestoredNumber);

/// <summary>
/// What a restore did: the version that keeps the guide as it was before (null when the latest version already did),
/// the version it made, and how many steps kept their screenshot because the version's could not come back.
/// </summary>
public sealed record RestoreResult(StepOutcome Outcome, string? Error = null, int? BeforeNumber = null, int? RestoredNumber = null, int KeptImages = 0);

/// <summary>
/// EDT-12 (ADR 0057): a guide's versions. Nabu makes one when an editing session has been quiet for
/// <see cref="QuietPeriod"/> (<see cref="VersionSubscriber"/>), before the first change of a guide that has none (so
/// a guide made before versions existed has its starting point), when a person saves one with a name, when the guide
/// is published (COL-04), and around a restore. Versions are compared row by row and word by word, and restored.
/// </summary>
public sealed class VersionService(
    NabuDbContext db,
    RichTextSanitizer sanitizer,
    IBlobStore blobs,
    Privacy.RedactionReviewService reviews,
    IJobQueue jobs,
    IDomainEvents events,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<VersionService> logger)
{
    /// <summary>How long a guide must go unchanged before Nabu keeps a version of it.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(10);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The guide as it is stored now, as a version keeps it; null when the guide does not exist.</summary>
    public async Task<GuideSnapshot?> SnapshotAsync(Guid guideId, CancellationToken cancellationToken)
    {
        var guide = await db.Guides.AsNoTracking().Where(g => g.Id == guideId).Select(g => new { g.Title, g.DescriptionHtml, g.DescriptionText }).SingleOrDefaultAsync(cancellationToken);
        if (guide is null)
        {
            return null;
        }

        var steps = await db.Steps.AsNoTracking()
            .Where(s => s.GuideId == guideId)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedUtc)
            .ToListAsync(cancellationToken);
        return new GuideSnapshot(guide.Title, guide.DescriptionHtml, [.. steps.Select(RowOf)]) { DescriptionText = guide.DescriptionText };
    }

    /// <summary>
    /// COL-04: a row of a version as a step that is never saved, so pages, exports and image addresses show a published
    /// version the way they show the guide.
    /// </summary>
    public static Step StepOf(Guid guideId, SnapshotRow row, int sortOrder, DateTime at)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new Step
        {
            Id = row.Id,
            GuideId = guideId,
            SortOrder = sortOrder,
            Kind = row.Kind,
            CalloutStyle = row.CalloutStyle,
            ActionType = row.Action,
            InstructionHtml = row.InstructionHtml,
            InstructionText = row.InstructionText,
            PageUrl = row.PageUrl,
            PageTitle = row.PageTitle,
            TypedValue = row.TypedValue,
            TargetJson = row.TargetJson,
            ImageBlobKey = row.Image?.Key,
            ImageWidth = row.Image?.Width,
            ImageHeight = row.Image?.Height,
            ViewJson = row.Image?.ViewJson,
            ImageFlattenedUtc = row.Image?.FlattenedUtc,
            NeedsReview = row.NeedsReview,
            SourceGuideId = row.CopiedFrom?.GuideId,
            SourceStepId = row.CopiedFrom?.StepId,
            CreatedUtc = at,
            UpdatedUtc = at,
        };
    }

    private static SnapshotRow RowOf(Step s) => new(
        s.Id,
        s.Kind,
        s.ActionType,
        s.InstructionHtml,
        s.InstructionText,
        s.CalloutStyle,
        s.PageUrl,
        s.PageTitle,
        s.TypedValue,
        s.TargetJson,
        s is { ImageBlobKey: { } key, ImageWidth: { } width, ImageHeight: { } height }
            ? new SnapshotImage(key, width, height, s.ViewJson, s.ImageFlattenedUtc, s.FlattenDueUtc)
            : null,
        s.NeedsReview)
    {
        CopiedFrom = StepSource.Of(s),
    };

    /// <summary>
    /// Keeps a version of the guide as it is stored now. An automatic version equal to the latest is not made (null);
    /// the other kinds always are. Null too when the guide does not exist, or has nothing in it yet.
    /// </summary>
    public async Task<GuideVersion?> CreateAsync(Guid guideId, GuideVersionKind kind, string? name, Guid? authorId, int? restoredNumber, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(guideId, cancellationToken);
        return snapshot is null ? null : await CreateAsync(guideId, kind, name, authorId, restoredNumber, snapshot, cancellationToken);
    }

    /// <summary>
    /// The automatic version made once a guide's editing has gone quiet (EDT-12), unless the guide is as its latest
    /// version keeps it. Its making is announced, in the same transaction, as <see cref="GuideContentChanged"/>
    /// (EXT-03, ADR 0065): webhooks send it as <c>guide.updated</c>.
    /// </summary>
    public async Task<GuideVersion?> CreateAutomaticAsync(Guid guideId, Guid? editorId, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(guideId, cancellationToken);
        var workspaceId = await db.Guides.AsNoTracking().Where(g => g.Id == guideId).Select(g => (Guid?)g.WorkspaceId).SingleOrDefaultAsync(cancellationToken);
        return snapshot is null || workspaceId is null
            ? null
            : await CreateCoreAsync(guideId, GuideVersionKind.Automatic, null, editorId, null, snapshot, version =>
                events.Raise(new GuideContentChanged(guideId, snapshot.Title, version.Number) { WorkspaceId = workspaceId, ActorUserId = editorId }), cancellationToken);
    }

    /// <summary>Keeps <paramref name="snapshot"/> as a version of the guide (COL-04: one with its blurs drawn in).</summary>
    public Task<GuideVersion?> CreateAsync(Guid guideId, GuideVersionKind kind, string? name, Guid? authorId, int? restoredNumber, GuideSnapshot snapshot, CancellationToken cancellationToken) =>
        CreateCoreAsync(guideId, kind, name, authorId, restoredNumber, snapshot, announce: null, cancellationToken);

    private async Task<GuideVersion?> CreateCoreAsync(
        Guid guideId,
        GuideVersionKind kind,
        string? name,
        Guid? authorId,
        int? restoredNumber,
        GuideSnapshot snapshot,
        Action<GuideVersion>? announce,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (kind == GuideVersionKind.Automatic && snapshot.Rows.Count == 0 && snapshot.DescriptionHtml.Length == 0)
        {
            return null;
        }

        var (data, hash) = GuideSnapshots.Write(snapshot);
        for (var attempt = 1; ; attempt++)
        {
            var latest = await LatestAsync(guideId, cancellationToken);
            // AI-02 (ADR 0062): a version before an AI change is not needed either when the latest one has the guide as it is.
            if (kind is GuideVersionKind.Automatic or GuideVersionKind.BeforeAiChange && latest is not null && latest.ContentHash.AsSpan().SequenceEqual(hash))
            {
                return null;
            }

            var version = Add(guideId, (latest?.Number ?? 0) + 1, kind, name, authorId, restoredNumber, snapshot, data, hash);
            announce?.Invoke(version);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Version {Number} ({Kind}) of guide {GuideId} kept.", version.Number, kind, guideId);
                return version;
            }
            catch (DbUpdateException ex) when (attempt < 3 && ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                // Another version took the number first: try again with the next one.
                db.ChangeTracker.Clear();
            }
        }
    }

    private sealed record Latest(int Number, byte[] ContentHash);

    private Task<Latest?> LatestAsync(Guid guideId, CancellationToken cancellationToken) =>
        db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guideId)
            .OrderByDescending(v => v.Number)
            .Select(v => new Latest(v.Number, v.ContentHash))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Stages a version and the images it shows in the unit of work.</summary>
    private GuideVersion Add(Guid guideId, int number, GuideVersionKind kind, string? name, Guid? authorId, int? restoredNumber, GuideSnapshot snapshot, byte[] data, byte[] hash)
    {
        var version = new GuideVersion
        {
            GuideId = guideId,
            Number = number,
            Kind = kind,
            Name = name,
            AuthorId = authorId,
            CreatedUtc = Now,
            Title = snapshot.Title,
            StepCount = snapshot.StepCount,
            Snapshot = data,
            ContentHash = hash,
            RestoredNumber = restoredNumber,
        };
        db.GuideVersions.Add(version);
        db.GuideVersionImages.AddRange(ImagesOf(guideId, version.Id, snapshot));
        return version;
    }

    /// <summary>
    /// ADR 0057: the images a version shows. One whose blurs are still in review is listed for the media endpoint but
    /// not kept alive (PRV-07): once the review ends, the workspace's originals policy decides what becomes of it.
    /// </summary>
    private static IEnumerable<GuideVersionImage> ImagesOf(Guid guideId, Guid versionId, GuideSnapshot snapshot) =>
        snapshot.Rows
            .Select(r => r.Image)
            .OfType<SnapshotImage>()
            .Select(i => new GuideVersionImage
            {
                VersionId = versionId,
                GuideId = guideId,
                BlobKey = i.Key,
                SourceHash = ImageSource.Hash(i.Key, i.ViewJson),
                KeepsBlob = !StepView.Parse(i.ViewJson).BlurredRegions.Any(),
            })
            .DistinctBy(i => Convert.ToHexString(i.SourceHash));

    /// <summary>The guide's versions, newest first.</summary>
    public async Task<IReadOnlyList<VersionSummary>> ListAsync(Guid guideId, CancellationToken cancellationToken) =>
        await (from v in db.GuideVersions.AsNoTracking()
               where v.GuideId == guideId
               orderby v.Number descending
               join u in db.Users on v.AuthorId equals u.Id into authors
               from a in authors.DefaultIfEmpty()
               select new VersionSummary(v.Number, v.Kind, v.Name, v.AuthorId, a == null ? null : a.DisplayName, v.CreatedUtc, v.Title, v.StepCount, v.RestoredNumber))
            .ToListAsync(cancellationToken);

    /// <summary>
    /// EDT-12: keeps the guide as it is now, under a name or without one (a blank name), as a named version: the
    /// history keeps those for good.
    /// </summary>
    public async Task<GuideVersion?> SaveNamedAsync(GuideAccess access, string? name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var version = await CreateAsync(access.Guide.Id, GuideVersionKind.Named, OptionalNameOf(name), access.UserId, null, cancellationToken);
        if (version is not null)
        {
            events.Raise(new GuideVersionSaved(access.Guide.Id, access.Guide.Title, version.Number, version.Name) { WorkspaceId = access.Guide.WorkspaceId, ActorUserId = access.UserId });
            await db.SaveChangesAsync(cancellationToken);
        }

        return version;
    }

    /// <summary>
    /// EDT-12: names a version, or renames it. An automatic version that gets a name becomes a named one, which the
    /// history keeps for good. False when the guide has no version of that number.
    /// </summary>
    public async Task<bool> RenameAsync(Guid guideId, int number, string name, CancellationToken cancellationToken)
    {
        var clean = NameOf(name);
        return await db.GuideVersions.Where(v => v.GuideId == guideId && v.Number == number)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(v => v.Name, clean)
                    .SetProperty(v => v.Kind, v => v.Kind == GuideVersionKind.Automatic ? GuideVersionKind.Named : v.Kind),
                cancellationToken) > 0;
    }

    /// <summary>A version's name as stored: one line, trimmed, at most <see cref="GuideVersion.NameMaxLength"/> characters.</summary>
    public static string NameOf(string name)
    {
        var line = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= GuideVersion.NameMaxLength ? line : line[..GuideVersion.NameMaxLength].TrimEnd();
    }

    /// <summary>EDT-12: <see cref="NameOf"/>, or null for a blank name (a version saved without one).</summary>
    public static string? OptionalNameOf(string? name) => string.IsNullOrWhiteSpace(name) ? null : NameOf(name);

    /// <summary>
    /// EDT-12: compares version <paramref name="number"/> with version <paramref name="other"/>, or with the guide as
    /// it is now when that is null. Null when either version does not exist.
    /// </summary>
    public async Task<VersionDiff?> CompareAsync(Guid guideId, int number, int? other, CancellationToken cancellationToken)
    {
        var before = await ReadAsync(guideId, number, cancellationToken);
        var after = other is { } n ? await ReadAsync(guideId, n, cancellationToken) : await SnapshotAsync(guideId, cancellationToken);
        return before is null || after is null ? null : VersionComparer.Compare(before, after);
    }

    /// <summary>
    /// ADR 0057: the screenshot a version shows on a row, with its layers then; null when it shows none, or when blurs
    /// were flattened into that screenshot since (PRV-07: a version never shows it again, not even as blurred then).
    /// </summary>
    public async Task<SnapshotImage?> ImageAsync(Guid guideId, int number, Guid rowId, CancellationToken cancellationToken)
    {
        var version = await db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guideId && v.Number == number)
            .Select(v => new { v.Id, v.Snapshot })
            .SingleOrDefaultAsync(cancellationToken);
        if (version is null || GuideSnapshots.Read(version.Snapshot).Rows.FirstOrDefault(r => r.Id == rowId)?.Image is not { } image)
        {
            return null;
        }

        var hash = ImageSource.Hash(image.Key, image.ViewJson);
        return await db.GuideVersionImages.AsNoTracking().AnyAsync(i => i.VersionId == version.Id && i.SourceHash == hash && !i.Redacted, cancellationToken)
            ? image
            : null;
    }

    /// <summary>One version's snapshot; null when the guide has no version of that number.</summary>
    public async Task<GuideSnapshot?> ReadAsync(Guid guideId, int number, CancellationToken cancellationToken)
    {
        var data = await db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guideId && v.Number == number)
            .Select(v => v.Snapshot)
            .SingleOrDefaultAsync(cancellationToken);
        return data is null ? null : GuideSnapshots.Read(data);
    }

    /// <summary>
    /// EDT-12 (ADR 0057): makes the guide as version <paramref name="number"/> was: its title and description, and its
    /// rows in that order: rows that were deleted come back (made again with the same id if they were purged), and rows
    /// the version did not have are deleted (restorable for <see cref="StepService.UndoWindow"/>). Comments stay on
    /// the rows they were made on. The guide as it was is kept first as a version, unless the latest version already
    /// has it, so the restore can itself be undone; then the restore makes a version of its own.
    /// </summary>
    /// <remarks>
    /// PRV-07 (ADR 0043): blurs flattened since stay flattened. A step whose screenshot was flattened from the version's
    /// keeps the flattened one; a screenshot that was flattened elsewhere in the guide, or whose file has gone, does not
    /// come back (the step keeps the one it has, counted in <see cref="RestoreResult.KeptImages"/>); and a screenshot the
    /// version shows with blurs not yet flattened is flattened at once, unless its step is in review.
    /// </remarks>
    public async Task<RestoreResult> RestoreAsync(GuideAccess access, int number, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return new RestoreResult(StepOutcome.Invalid, l["You cannot edit this guide."]);
        }

        var guide = access.Guide;
        var target = await db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guide.Id && v.Number == number)
            .Select(v => new { v.Id, v.Snapshot })
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return new RestoreResult(StepOutcome.NotFound);
        }

        var snapshot = GuideSnapshots.Read(target.Snapshot);
        var redacted = (await db.GuideVersionImages.AsNoTracking()
                .Where(i => i.VersionId == target.Id && i.Redacted)
                .Select(i => i.BlobKey)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);

        // Every row the guide ever had that is still stored, tracked: a change made by someone else after this read
        // fails the save (row versions), so the version kept below is exactly what the restore replaces.
        var existing = await db.Steps.IgnoreQueryFilters().Where(s => s.GuideId == guide.Id).ToDictionaryAsync(s => s.Id, cancellationToken);
        if (db.Entry(guide).State == EntityState.Detached)
        {
            db.Guides.Attach(guide);
        }

        var current = new GuideSnapshot(
            guide.Title,
            guide.DescriptionHtml,
            [.. existing.Values.Where(s => s.DeletedUtc is null).OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedUtc).Select(RowOf)])
        {
            DescriptionText = guide.DescriptionText,
        };
        var (data, hash) = GuideSnapshots.Write(current);
        var latest = await LatestAsync(guide.Id, cancellationToken);
        GuideVersion? before = null;
        if (latest is null || !latest.ContentHash.AsSpan().SequenceEqual(hash))
        {
            before = Add(guide.Id, (latest?.Number ?? 0) + 1, GuideVersionKind.BeforeRestore, null, access.UserId, number, current, data, hash);
        }

        var now = Now;
        var flatten = new List<Guid>();
        var kept = 0;
        var restored = new HashSet<Guid>();
        for (var i = 0; i < snapshot.Rows.Count; i++)
        {
            var row = snapshot.Rows[i];
            if (!existing.TryGetValue(row.Id, out var step))
            {
                step = new Step { Id = row.Id, GuideId = guide.Id, CreatedUtc = now };
                db.Steps.Add(step);
            }

            restored.Add(row.Id);
            step.DeletedUtc = null;
            step.SortOrder = i;
            step.Kind = row.Kind;
            step.CalloutStyle = row.Kind == StepKind.Callout ? row.CalloutStyle ?? CalloutStyle.Note : null;
            step.ActionType = row.Action;
            step.InstructionHtml = row.InstructionHtml;
            step.InstructionText = row.InstructionText;
            step.PageUrl = row.PageUrl;
            step.PageTitle = row.PageTitle;
            step.TypedValue = row.TypedValue;
            step.TargetJson = row.TargetJson;
            step.NeedsReview = row.NeedsReview;
            step.SourceGuideId = row.CopiedFrom?.GuideId;
            step.SourceStepId = row.CopiedFrom?.StepId;
            step.UpdatedUtc = now;
            if (!await RestoreImageAsync(step, row.Image, redacted, flatten, cancellationToken))
            {
                kept++;
            }
        }

        foreach (var step in existing.Values.Where(s => !restored.Contains(s.Id) && s.DeletedUtc is null))
        {
            step.DeletedUtc = now;
            step.UpdatedUtc = now;
            jobs.Enqueue(new PurgeDeletedStepJob(step.Id), now + StepService.UndoWindow);
        }

        var description = sanitizer.Sanitize(snapshot.DescriptionHtml);
        guide.Title = snapshot.Title;
        guide.DescriptionHtml = description.Html;
        guide.DescriptionText = description.Text;
        guide.UpdatedUtc = now;
        jobs.Enqueue(new RenderStepImagesJob(guide.Id), workspaceId: guide.WorkspaceId);
        events.Raise(new GuideVersionRestored(guide.Id, guide.Title, number, before?.Number) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Someone changed the guide, or a version was made, since it was read: nothing was saved.
            db.ChangeTracker.Clear();
            return new RestoreResult(StepOutcome.Conflict, l["Someone else changed this guide in the meantime. Try again."]);
        }

        // PRV-07: what was flattened since stays so: the version's screenshot is flattened again before anyone edits it.
        foreach (var id in flatten)
        {
            await reviews.FlattenAsync(id, cancellationToken);
        }

        // The restore's own version, made once the screenshots are as they stay.
        var made = await CreateAsync(guide.Id, GuideVersionKind.Restored, null, access.UserId, number, cancellationToken);
        logger.LogInformation("Guide {GuideId} restored to version {Number} by {UserId}.", guide.Id, number, access.UserId);
        return new RestoreResult(StepOutcome.Saved, BeforeNumber: before?.Number, RestoredNumber: made?.Number, KeptImages: kept);
    }

    /// <summary>
    /// Gives a restored step the screenshot of the version. False when it cannot come back (blurs were flattened into
    /// it since, or its file has gone): the step keeps the screenshot it has.
    /// </summary>
    private async Task<bool> RestoreImageAsync(Step step, SnapshotImage? image, HashSet<string> redacted, List<Guid> flatten, CancellationToken cancellationToken)
    {
        if (image is null)
        {
            step.ImageBlobKey = null;
            step.ImageWidth = null;
            step.ImageHeight = null;
            step.ViewJson = null;
            step.OriginalBlobKey = null;
            step.ImageFlattenedUtc = null;
            step.FlattenDueUtc = null;
            return true;
        }

        var view = StepView.Parse(image.ViewJson);
        var blurred = view.BlurredRegions.Any();
        var inReview = step.FlattenDueUtc is not null;
        if (step.ImageBlobKey == image.Key)
        {
            // The same picture: only its layers change, and where it stands in the review stays as it is.
            step.ViewJson = image.ViewJson;
            if (blurred && !inReview)
            {
                flatten.Add(step.Id);
            }

            return true;
        }

        if (step.OriginalBlobKey == image.Key)
        {
            // The step shows the flattened form of the version's picture: it keeps it, with the version's other layers.
            var layers = view with { Blurs = [], Redactions = [] };
            step.ViewJson = layers.IsEmpty && layers.Highlight is null ? null : layers.ToJson();
            return true;
        }

        if (redacted.Contains(image.Key) || !await blobs.ExistsAsync(image.Key, cancellationToken))
        {
            return false;
        }

        step.ImageBlobKey = image.Key;
        step.ImageWidth = image.Width;
        step.ImageHeight = image.Height;
        step.ViewJson = image.ViewJson;
        step.OriginalBlobKey = null;
        step.ImageFlattenedUtc = image.FlattenedUtc;
        if (!blurred)
        {
            step.FlattenDueUtc = null;
        }
        else if (!inReview)
        {
            flatten.Add(step.Id);
        }

        return true;
    }
}
