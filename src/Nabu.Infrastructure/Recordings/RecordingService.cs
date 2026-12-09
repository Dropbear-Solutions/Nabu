using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Common;
using Nabu.Core.Features;
using Nabu.Core.Generation;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Recordings;

public enum UploadOutcome
{
    Stored,
    Invalid,

    /// <summary>The recording is no longer accepting events (it was completed, failed or abandoned).</summary>
    Closed,

    /// <summary>Recording API v1.1: the step conflicts with another (its order is taken, or it had another order).</summary>
    Conflict,
}

/// <param name="ImageError">True when <see cref="Error"/> is about the screenshot rather than the event.</param>
/// <param name="Step">Recording API v1.1: the step as the server now holds it.</param>
public sealed record UploadResult(UploadOutcome Outcome, string? Error = null, bool ImageError = false, UploadedStep? Step = null)
{
    public static UploadResult Stored { get; } = new(UploadOutcome.Stored);
}

public enum CompleteOutcome
{
    /// <summary>Generation was queued (or already had been: completing twice is harmless).</summary>
    Queued,
    Invalid,

    /// <summary>The recording failed or was already turned into a guide.</summary>
    Closed,

    /// <summary>Fewer events arrived than the extension sent; it should upload the missing ones and complete again.</summary>
    Incomplete,
}

/// <param name="MissingSequences">v0.1: the sequence numbers that have not arrived.</param>
/// <param name="MissingStepIds">v1.1: the steps that have not arrived.</param>
/// <param name="MissingImageStepIds">v1.1: the steps whose screenshot, sent in chunks, has not all arrived.</param>
public sealed record CompleteResult(
    CompleteOutcome Outcome,
    string? Error = null,
    IReadOnlyList<int>? MissingSequences = null,
    IReadOnlyList<Guid>? MissingStepIds = null,
    IReadOnlyList<Guid>? MissingImageStepIds = null);

/// <summary>ADR 0045: what a recording API v1.1 client says when it starts a recording.</summary>
/// <param name="Source">
/// What is recording. <see cref="RecordingSource.Desktop"/> is accepted only while the server's
/// <c>Features:DesktopUpload</c> is on (DSK-06, ADR 0068).
/// </param>
/// <param name="ClientId">The id the client gave the recording, so starting it again returns the same one.</param>
public sealed record StartRecordingRequest(RecordingSource Source = RecordingSource.Browser, Guid? ClientId = null);

/// <param name="Created">False when a recording with the same client id already existed and was returned.</param>
public sealed record StartRecordingResult(Recording? Recording, bool Created, string? Error, bool Conflict = false)
{
    public bool Succeeded => Recording is not null;
}

/// <summary>
/// CAP-08: the server side of uploading a recording. The extension starts a recording, uploads each event with its
/// screenshot, then completes it; a job then generates the guide (GEN-01). Only the person who recorded can see or
/// change a recording, and only while they may still record in its workspace. Recording API v1.1 (ADR 0045, the
/// other part of this class) identifies steps by the id the client gave them and takes large screenshots in chunks.
/// The Windows desktop recorder (DSK-06, ADR 0068) uploads through the same calls, with <c>source: desktop</c>, while
/// <c>Features:DesktopUpload</c> is on.
/// </summary>
public sealed partial class RecordingService(
    NabuDbContext db,
    IBlobStore blobs,
    IImageProcessor images,
    IJobQueue jobs,
    IFeatureFlags features,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<RecordingService> logger)
{
    public const string BlobFolder = "recordings";
    public const int MaxEvents = 1000;
    public const int MaxImageSide = 8192;
    public const long MaxImageBytes = 25L * 1024 * 1024;

    /// <summary>Screenshots are stored losslessly: text stays sharp and blurred regions are exact for the renderer.</summary>
    public static readonly ImageProcessingOptions ScreenshotOptions = new()
    {
        MaxWidth = MaxImageSide,
        MaxHeight = MaxImageSide,
        Lossless = true,
        Quality = 50,
        MaxInputBytes = MaxImageBytes,
        MaxInputPixels = 40_000_000,
    };

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Starts a recording in <paramref name="workspaceId"/>. Only editors and above may record.</summary>
    public async Task<OperationResult<Recording>> StartAsync(Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        var result = await StartAsync(workspaceId, userId, role, new StartRecordingRequest(), cancellationToken);
        return result.Recording is { } recording ? OperationResult<Recording>.Ok(recording) : OperationResult<Recording>.Fail(result.Error!);
    }

    /// <summary>
    /// Starts a recording in <paramref name="workspaceId"/> (ADR 0045). With a client id, starting again returns the
    /// recording already started with it, whatever its state, so a client that lost the answer can safely ask again.
    /// </summary>
    public async Task<StartRecordingResult> StartAsync(Guid workspaceId, Guid userId, WorkspaceRole role, StartRecordingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!WorkspacePermissions.CanRecord(role))
        {
            return new StartRecordingResult(null, false, l["Viewers cannot record guides."]);
        }

        if (request.Source != RecordingSource.Browser && !(request.Source == RecordingSource.Desktop && features.IsEnabled(Feature.DesktopUpload)))
        {
            // DSK-06 (ADR 0020, ADR 0068): the desktop recorder's uploads wait for Features:DesktopUpload.
            return new StartRecordingResult(null, false, l["This server does not take recordings from the desktop recorder yet."]);
        }

        if (request.ClientId is { } clientId && await FindByClientIdAsync(userId, clientId, cancellationToken) is { } existing)
        {
            return Existing(existing, workspaceId);
        }

        var recording = new Recording { WorkspaceId = workspaceId, UserId = userId, StartedUtc = Now, Source = request.Source, ClientId = request.ClientId };
        db.Recordings.Add(recording);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (request.ClientId is { } raced && ex.InnerException is SqlException { Number: 2627 or 2601 })
        {
            // The same start, retried while the first was still being saved.
            db.Entry(recording).State = EntityState.Detached;
            return Existing((await FindByClientIdAsync(userId, raced, cancellationToken))!, workspaceId);
        }

        logger.LogInformation("Recording {RecordingId} started in workspace {WorkspaceId} by {UserId}.", recording.Id, workspaceId, userId);
        return new StartRecordingResult(recording, true, null);
    }

    /// <summary>
    /// The recording, if <paramref name="userId"/> made it and may still record in its workspace; otherwise null, so
    /// that nobody else can tell whether it exists.
    /// </summary>
    public Task<Recording?> FindAsync(Guid recordingId, Guid userId, CancellationToken cancellationToken) =>
        (from r in db.Recordings
         join m in db.WorkspaceMembers on new { r.WorkspaceId, r.UserId } equals new { m.WorkspaceId, m.UserId }
         where r.Id == recordingId && r.UserId == userId && m.Role >= WorkspaceRole.Editor
         select r)
        .SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Stores one event and its optional screenshot. Uploading the same sequence number again replaces it, so the
    /// extension can safely retry after a network error. Sensitive values never reach the database (PRV-01).
    /// </summary>
    public async Task<UploadResult> AddEventAsync(Recording recording, string? eventJson, Stream? image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (recording.Status != RecordingStatus.Uploading)
        {
            return new UploadResult(UploadOutcome.Closed, l["This recording has already been completed."]);
        }

        if (!RecordedEvent.TryParse(eventJson, out var parsed, out var error))
        {
            return new UploadResult(UploadOutcome.Invalid, error);
        }

        if (recording.Source != RecordingSource.Browser)
        {
            // The v0.1 call is for v0.1 browser extensions; the desktop recorder speaks v1.1 only.
            return new UploadResult(UploadOutcome.Invalid, l["The desktop recorder uploads steps with PUT and event format version 2."]);
        }

        var existing = await db.RecordingEvents.AsNoTracking()
            .Where(e => e.RecordingId == recording.Id && e.Sequence == parsed.Sequence)
            .Select(e => new { e.ImageBlobKey })
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is null && await db.RecordingEvents.CountAsync(e => e.RecordingId == recording.Id, cancellationToken) >= MaxEvents)
        {
            return new UploadResult(UploadOutcome.Invalid, l["A recording can have at most {0} steps. Stop and start a new recording.", MaxEvents]);
        }

        ProcessedImage? screenshot = null;
        if (image is not null)
        {
            try
            {
                screenshot = await images.ProcessAsync(image, ScreenshotOptions, cancellationToken);
            }
            catch (InvalidImageException ex)
            {
                return new UploadResult(UploadOutcome.Invalid, ex.Message, ImageError: true);
            }
        }

        var key = await StoreScreenshotAsync(recording.Id, screenshot, cancellationToken);
        var row = new RecordingEvent
        {
            RecordingId = recording.Id,
            Sequence = parsed.Sequence,
            EventJson = parsed.ToJson(),
            ImageBlobKey = key,
            ImageWidth = screenshot?.Width,
            ImageHeight = screenshot?.Height,
            ReceivedUtc = Now,
        };

        if (existing is null)
        {
            try
            {
                await InsertAsync(row, cancellationToken);
                return UploadResult.Stored;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2627 or 2601 })
            {
                // A retry of the same upload raced this one and won; the result is the same.
                await DeleteBlobAsync(key, cancellationToken);
                return UploadResult.Stored;
            }
        }

        var updated = await db.RecordingEvents
            .Where(e => e.RecordingId == recording.Id && e.Sequence == parsed.Sequence)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(e => e.EventJson, row.EventJson)
                    .SetProperty(e => e.ImageBlobKey, row.ImageBlobKey)
                    .SetProperty(e => e.ImageWidth, row.ImageWidth)
                    .SetProperty(e => e.ImageHeight, row.ImageHeight)
                    .SetProperty(e => e.ReceivedUtc, row.ReceivedUtc),
                cancellationToken);
        if (updated == 0)
        {
            await DeleteBlobAsync(key, cancellationToken);
            return UploadResult.Stored;
        }

        if (existing.ImageBlobKey is { } replaced && replaced != key)
        {
            await DeleteBlobAsync(replaced, cancellationToken);
        }

        return UploadResult.Stored;
    }

    /// <summary>
    /// Ends the upload and queues generation. When <paramref name="expectedEvents"/> is given, every sequence number
    /// from 1 to it must have arrived, so a lost upload is reported instead of silently missing from the guide.
    /// </summary>
    public async Task<CompleteResult> CompleteAsync(Recording recording, int? expectedEvents, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (Finished(recording) is { } finished)
        {
            return finished;
        }

        if (expectedEvents is < 1 or > MaxEvents)
        {
            return new CompleteResult(CompleteOutcome.Invalid, $"eventCount must be between 1 and {MaxEvents}.");
        }

        var sequences = await db.RecordingEvents.Where(e => e.RecordingId == recording.Id).Select(e => e.Sequence).ToListAsync(cancellationToken);
        if (sequences.Count == 0)
        {
            return new CompleteResult(CompleteOutcome.Invalid, l["Nothing was recorded. Record at least one step."]);
        }

        if (expectedEvents is { } expected)
        {
            var missing = Enumerable.Range(1, expected).Except(sequences).Take(100).ToList();
            if (missing.Count > 0)
            {
                return new CompleteResult(CompleteOutcome.Incomplete, missing.Count == 1 ? l["1 step has not been uploaded yet."] : l["{0} steps have not been uploaded yet.", missing.Count], missing);
            }
        }

        return await QueueGenerationAsync(recording, sequences.Count, cancellationToken);
    }

    /// <summary>
    /// Recording API v1.1 (ADR 0045): ends the upload of exactly the steps <paramref name="stepIds"/> names and queues
    /// generation. A step that has not arrived, or whose screenshot is still arriving in chunks, is reported, so the
    /// client sends it again; a step the server holds that is not named is left out of the guide and deleted.
    /// </summary>
    public async Task<CompleteResult> CompleteAsync(Recording recording, IReadOnlyCollection<Guid> stepIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(stepIds);
        if (Finished(recording) is { } finished)
        {
            return finished;
        }

        if (stepIds.Count is < 1 or > MaxEvents || stepIds.Distinct().Count() != stepIds.Count)
        {
            return new CompleteResult(CompleteOutcome.Invalid, l["List between 1 and {0} different step ids.", MaxEvents]);
        }

        var rows = await db.RecordingEvents.AsNoTracking()
            .Where(e => e.RecordingId == recording.Id)
            .Select(e => new { e.Sequence, e.ClientId, e.ImageBlobKey, e.ImageUploadBytes })
            .ToListAsync(cancellationToken);
        var held = rows.Where(r => r.ClientId is not null).ToDictionary(r => r.ClientId!.Value);
        var missing = stepIds.Where(id => !held.ContainsKey(id)).Take(100).ToList();
        var missingImages = stepIds.Where(id => held.TryGetValue(id, out var row) && row.ImageUploadBytes is not null && row.ImageBlobKey is null).Take(100).ToList();
        if (missing.Count > 0 || missingImages.Count > 0)
        {
            var count = missing.Count + missingImages.Count;
            return new CompleteResult(
                CompleteOutcome.Incomplete,
                count == 1 ? l["1 step has not been uploaded yet."] : l["{0} steps have not been uploaded yet.", count],
                MissingStepIds: missing,
                MissingImageStepIds: missingImages);
        }

        var wanted = stepIds.ToHashSet();
        foreach (var extra in rows.Where(r => r.ClientId is not { } id || !wanted.Contains(id)))
        {
            await DeleteStepAsync(recording.Id, extra.Sequence, extra.ImageBlobKey, extra.ClientId, cancellationToken);
        }

        return await QueueGenerationAsync(recording, stepIds.Count, cancellationToken);
    }

    private CompleteResult? Finished(Recording recording) => recording.Status switch
    {
        RecordingStatus.Generating => new CompleteResult(CompleteOutcome.Queued),
        RecordingStatus.Complete or RecordingStatus.Failed => new CompleteResult(CompleteOutcome.Closed, l["This recording has already been completed."]),
        _ => null,
    };

    /// <summary>Claims the transition and queues the job atomically, so completing twice (a retried request) queues one job.</summary>
    private async Task<CompleteResult> QueueGenerationAsync(Recording recording, int eventCount, CancellationToken cancellationToken)
    {
        var now = Now;
        var claimed = await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var changed = await db.Recordings
                .Where(r => r.Id == recording.Id && r.Status == RecordingStatus.Uploading)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, RecordingStatus.Generating).SetProperty(r => r.CompletedUtc, now), ct);
            if (changed == 0)
            {
                return false;
            }

            var job = jobs.Enqueue(new GenerateGuideJob(recording.Id));
            try
            {
                await db.SaveChangesAsync(ct);
            }
            finally
            {
                db.Entry(job).State = EntityState.Detached;
            }

            await transaction.CommitAsync(ct);
            return true;
        }, cancellationToken);

        if (!claimed)
        {
            await db.Entry(recording).ReloadAsync(cancellationToken);
            return recording.Status == RecordingStatus.Generating
                ? new CompleteResult(CompleteOutcome.Queued)
                : new CompleteResult(CompleteOutcome.Closed, l["This recording has already been completed."]);
        }

        recording.Status = RecordingStatus.Generating;
        recording.CompletedUtc = now;
        logger.LogInformation("Recording {RecordingId} uploaded with {Count} events; generating its guide.", recording.Id, eventCount);
        return new CompleteResult(CompleteOutcome.Queued);
    }

    private Task<Recording?> FindByClientIdAsync(Guid userId, Guid clientId, CancellationToken cancellationToken) =>
        db.Recordings.SingleOrDefaultAsync(r => r.UserId == userId && r.ClientId == clientId, cancellationToken);

    private StartRecordingResult Existing(Recording existing, Guid workspaceId) =>
        existing.WorkspaceId == workspaceId
            ? new StartRecordingResult(existing, false, null)
            : new StartRecordingResult(null, false, l["This recording was started in another workspace."], Conflict: true);

    private async Task<string?> StoreScreenshotAsync(Guid recordingId, ProcessedImage? screenshot, CancellationToken cancellationToken)
    {
        if (screenshot is null)
        {
            return null;
        }

        var key = BlobKeys.New(BlobFolder, recordingId, screenshot.Extension);
        using var content = new MemoryStream(screenshot.Data, writable: false);
        await blobs.PutAsync(key, content, cancellationToken);
        return key;
    }

    private async Task InsertAsync(RecordingEvent row, CancellationToken cancellationToken)
    {
        db.RecordingEvents.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.Entry(row).State = EntityState.Detached;
        }
    }

    private async Task DeleteBlobAsync(string? key, CancellationToken cancellationToken)
    {
        if (key is not null)
        {
            await blobs.DeleteAsync(key, CancellationToken.None);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }
}
