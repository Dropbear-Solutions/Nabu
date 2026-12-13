using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Generation;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;

namespace Nabu.Infrastructure.Recordings;

/// <summary>Recording API v1.1: a step as the server holds it after an upload (ADR 0045).</summary>
/// <param name="Id">The id the client gave the step when it captured it.</param>
/// <param name="Order">The step's place in the recording.</param>
/// <param name="HasImage">The step's screenshot has arrived (whole, or every chunk of it).</param>
/// <param name="ImageBytes">The size of the screenshot the step announced, when it is sent in chunks.</param>
/// <param name="ReceivedBytes">How much of that screenshot has arrived; the client continues from here.</param>
public sealed record UploadedStep(Guid Id, int Order, bool HasImage, long? ImageBytes, long? ReceivedBytes);

public enum ChunkOutcome
{
    /// <summary>The chunk was stored, or had already arrived. <see cref="ChunkResult.Complete"/> says whether that was the last one.</summary>
    Accepted,

    /// <summary>The chunk does not start where the received bytes end; the client continues from <see cref="ChunkResult.ReceivedBytes"/>.</summary>
    OutOfOrder,

    /// <summary>The request is malformed (range, size).</summary>
    Invalid,

    /// <summary>All the chunks arrived but they are not an acceptable image; the upload starts again from nothing.</summary>
    InvalidImage,

    /// <summary>The recording does not have this step, or the step did not announce a screenshot of this size.</summary>
    UnknownStep,

    /// <summary>The recording is no longer accepting uploads.</summary>
    Closed,
}

public sealed record ChunkResult(ChunkOutcome Outcome, long ReceivedBytes = 0, long? TotalBytes = null, bool Complete = false, string? Error = null);

/// <summary>
/// Recording API v1.1 (ADR 0045, NFR-07): steps are identified by the id the client gave them when they were captured,
/// so uploading one again replaces it, and a large screenshot can be sent in chunks that resume where the received bytes
/// end. The chunks are kept as blobs under the recording until the last one arrives; then the screenshot is checked and
/// stored exactly as one sent whole (size, decoding, re-encoding).
/// </summary>
public sealed partial class RecordingService
{
    /// <summary>The largest chunk of a screenshot one request may carry.</summary>
    public const int MaxChunkBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Stores step <paramref name="stepId"/> (event format version 2) and, if one is sent, its screenshot. Instead of
    /// the screenshot, <paramref name="imageBytes"/> may announce one that follows in chunks
    /// (<see cref="AppendImageChunkAsync"/>). Sending the step again replaces its event: a screenshot sent with it
    /// replaces the old one, the same announcement keeps what has arrived of it, and no screenshot removes it.
    /// </summary>
    public async Task<UploadResult> PutStepAsync(Recording recording, Guid stepId, string? eventJson, Stream? image, long? imageBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (recording.Status != RecordingStatus.Uploading)
        {
            return new UploadResult(UploadOutcome.Closed, l["This recording has already been completed."]);
        }

        if (!RecordedEvent.TryParse(eventJson, RecordedEvent.Version2, out var parsed, out var error))
        {
            return new UploadResult(UploadOutcome.Invalid, error);
        }

        // DSK-01 (ADR 0068): apps, controls and windows come only from the desktop recorder, which always sends them.
        if (parsed.IsDesktop != (recording.Source == RecordingSource.Desktop))
        {
            return new UploadResult(
                UploadOutcome.Invalid,
                parsed.IsDesktop ? l["Only a recording from the desktop recorder can name apps and controls."] : l["A step from the desktop recorder must name its app."]);
        }

        // DSK-07: an app the recorder must not capture never has a screenshot, whatever the client sends.
        if (parsed.Type == RecordedEventType.ExcludedApp)
        {
            image = null;
            imageBytes = null;
        }

        if (image is not null && imageBytes is not null)
        {
            return new UploadResult(UploadOutcome.Invalid, l["Send the screenshot with the step or announce its size, not both."], ImageError: true);
        }

        if (imageBytes is < 1 or > MaxImageBytes)
        {
            return new UploadResult(UploadOutcome.Invalid, l["A screenshot can be at most {0} MB.", MaxImageBytes / (1024 * 1024)], ImageError: true);
        }

        var existing = await StepRowAsync(recording.Id, stepId, cancellationToken);
        if (existing is not null && existing.Sequence != parsed.Sequence)
        {
            return new UploadResult(UploadOutcome.Conflict, l["A step keeps the order it was first sent with."]);
        }

        if (existing is null)
        {
            if (await db.RecordingEvents.AnyAsync(e => e.RecordingId == recording.Id && e.Sequence == parsed.Sequence, cancellationToken))
            {
                return new UploadResult(UploadOutcome.Conflict, l["Another step already has this order."]);
            }

            if (await db.RecordingEvents.CountAsync(e => e.RecordingId == recording.Id, cancellationToken) >= MaxEvents)
            {
                return new UploadResult(UploadOutcome.Invalid, l["A recording can have at most {0} steps. Stop and start a new recording.", MaxEvents]);
            }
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

        // The same announcement keeps the screenshot, or what has arrived of it; anything else starts it again.
        var keep = existing is not null && imageBytes is not null && existing.ImageUploadBytes == imageBytes;
        var key = await StoreScreenshotAsync(recording.Id, screenshot, cancellationToken);
        var row = new RecordingEvent
        {
            RecordingId = recording.Id,
            Sequence = parsed.Sequence,
            ClientId = stepId,
            EventJson = parsed.ToJson(),
            ImageBlobKey = keep ? existing!.ImageBlobKey : key,
            ImageWidth = keep ? existing!.ImageWidth : screenshot?.Width,
            ImageHeight = keep ? existing!.ImageHeight : screenshot?.Height,
            ImageUploadBytes = imageBytes,
            ImageReceivedBytes = keep ? existing!.ImageReceivedBytes : imageBytes is null ? null : 0,
            ReceivedUtc = Now,
        };

        if (existing is null)
        {
            try
            {
                await InsertAsync(row, cancellationToken);
                return Stored(row);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2627 or 2601 })
            {
                // The same step, retried while the first upload was still being saved, or another step that took the
                // order at the same moment. Whichever it was, the client sends the step again.
                await DeleteBlobAsync(key, cancellationToken);
                return await StepRowAsync(recording.Id, stepId, cancellationToken) is { } raced && raced.Sequence == parsed.Sequence
                    ? Stored(raced)
                    : new UploadResult(UploadOutcome.Conflict, l["Another step already has this order."]);
            }
        }

        var updated = await db.RecordingEvents
            .Where(e => e.RecordingId == recording.Id && e.ClientId == stepId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(e => e.EventJson, row.EventJson)
                    .SetProperty(e => e.ImageBlobKey, row.ImageBlobKey)
                    .SetProperty(e => e.ImageWidth, row.ImageWidth)
                    .SetProperty(e => e.ImageHeight, row.ImageHeight)
                    .SetProperty(e => e.ImageUploadBytes, row.ImageUploadBytes)
                    .SetProperty(e => e.ImageReceivedBytes, row.ImageReceivedBytes)
                    .SetProperty(e => e.ReceivedUtc, row.ReceivedUtc),
                cancellationToken);
        if (updated == 0)
        {
            await DeleteBlobAsync(key, cancellationToken);
            return new UploadResult(UploadOutcome.Conflict, l["The step changed while it was being uploaded. Send it again."]);
        }

        if (!keep)
        {
            await DeletePartsAsync(recording.Id, stepId, cancellationToken);
            if (existing!.ImageBlobKey is { } replaced && replaced != key)
            {
                await DeleteBlobAsync(replaced, cancellationToken);
            }
        }

        return Stored(row);
    }

    /// <summary>
    /// NFR-07: stores bytes <paramref name="start"/> to <paramref name="end"/> (inclusive) of step
    /// <paramref name="stepId"/>'s screenshot of <paramref name="totalBytes"/> bytes, which the step announced. A chunk
    /// must start where the received bytes end; one that arrived already is accepted again without being stored. When
    /// the last byte arrives, the screenshot is checked and stored as if it had been sent whole.
    /// </summary>
    public async Task<ChunkResult> AppendImageChunkAsync(Recording recording, Guid stepId, long start, long end, long totalBytes, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(content);
        if (recording.Status != RecordingStatus.Uploading)
        {
            return new ChunkResult(ChunkOutcome.Closed, Error: l["This recording has already been completed."]);
        }

        var length = end - start + 1;
        if (start < 0 || end < start || end >= totalBytes || totalBytes > MaxImageBytes || length > MaxChunkBytes)
        {
            return new ChunkResult(ChunkOutcome.Invalid, Error: l["Send a Content-Range of at most {0} MB within the announced screenshot.", MaxChunkBytes / (1024 * 1024)]);
        }

        var step = await StepRowAsync(recording.Id, stepId, cancellationToken);
        if (step is null || step.ImageUploadBytes != totalBytes)
        {
            return new ChunkResult(ChunkOutcome.UnknownStep, Error: l["Send the step with the size of its screenshot before the screenshot."]);
        }

        var received = step.ImageReceivedBytes ?? 0;
        if (start > received)
        {
            return new ChunkResult(ChunkOutcome.OutOfOrder, received, totalBytes, Error: l["The screenshot continues from byte {0}.", received]);
        }

        if (start == received && received < totalBytes)
        {
            var bytes = await ReadExactlyAsync(content, length, cancellationToken);
            if (bytes is null)
            {
                return new ChunkResult(ChunkOutcome.Invalid, Error: l["The chunk is not as long as its Content-Range says."]);
            }

            using (var chunk = new MemoryStream(bytes, writable: false))
            {
                await blobs.PutAsync(PartKey(recording.Id, stepId, start), chunk, cancellationToken);
            }

            var advanced = await db.RecordingEvents
                .Where(e => e.RecordingId == recording.Id && e.ClientId == stepId && e.ImageUploadBytes == totalBytes && e.ImageReceivedBytes == received)
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.ImageReceivedBytes, end + 1).SetProperty(e => e.ReceivedUtc, Now), cancellationToken);
            if (advanced == 0)
            {
                // A retry of this chunk got there first, or the step was sent again: say where it stands now.
                return await ChunkStateAsync(recording.Id, stepId, totalBytes, cancellationToken);
            }

            received = end + 1;
        }

        if (received < totalBytes)
        {
            return new ChunkResult(ChunkOutcome.Accepted, received, totalBytes);
        }

        return await FinishImageAsync(recording.Id, stepId, totalBytes, cancellationToken);
    }

    /// <summary>The chunks of a screenshot are kept under the recording, named by where they start.</summary>
    internal static string PartKey(Guid recordingId, Guid stepId, long start) =>
        $"{PartsFolder(recordingId)}{stepId:N}/{start.ToString("D12", CultureInfo.InvariantCulture)}.part";

    /// <summary>Every chunk of every screenshot of a recording that is still arriving.</summary>
    internal static string PartsFolder(Guid recordingId) => $"{BlobFolder}/{recordingId:N}/parts/";

    /// <summary>
    /// All the bytes arrived: the chunks are joined in order, checked as an uploaded screenshot is, and stored. Several
    /// requests may get here for the same screenshot (a retried last chunk); only one stores it.
    /// </summary>
    private async Task<ChunkResult> FinishImageAsync(Guid recordingId, Guid stepId, long totalBytes, CancellationToken cancellationToken)
    {
        var step = await StepRowAsync(recordingId, stepId, cancellationToken);
        if (step is null || step.ImageUploadBytes != totalBytes)
        {
            return new ChunkResult(ChunkOutcome.UnknownStep, Error: l["Send the step with the size of its screenshot before the screenshot."]);
        }

        if (step.ImageBlobKey is not null)
        {
            return new ChunkResult(ChunkOutcome.Accepted, totalBytes, totalBytes, Complete: true);
        }

        using var joined = new MemoryStream();
        while (joined.Length < totalBytes)
        {
            await using var part = await blobs.OpenReadAsync(PartKey(recordingId, stepId, joined.Length), cancellationToken);
            if (part is null)
            {
                break;
            }

            var before = joined.Length;
            await part.CopyToAsync(joined, cancellationToken);
            if (joined.Length == before)
            {
                break;
            }
        }

        ProcessedImage? screenshot = null;
        string? problem = null;
        if (joined.Length == totalBytes)
        {
            joined.Position = 0;
            try
            {
                screenshot = await images.ProcessAsync(joined, ScreenshotOptions, cancellationToken);
            }
            catch (InvalidImageException ex)
            {
                problem = ex.Message;
            }
        }

        if (screenshot is null)
        {
            // Lost or unusable chunks: start the screenshot again from its first byte.
            await db.RecordingEvents
                .Where(e => e.RecordingId == recordingId && e.ClientId == stepId && e.ImageUploadBytes == totalBytes && e.ImageBlobKey == null)
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.ImageReceivedBytes, 0L), cancellationToken);
            await DeletePartsAsync(recordingId, stepId, cancellationToken);
            return problem is null
                ? new ChunkResult(ChunkOutcome.OutOfOrder, 0, totalBytes, Error: l["The screenshot continues from byte {0}.", 0])
                : new ChunkResult(ChunkOutcome.InvalidImage, 0, totalBytes, Error: problem);
        }

        var key = await StoreScreenshotAsync(recordingId, screenshot, cancellationToken);
        var stored = await db.RecordingEvents
            .Where(e => e.RecordingId == recordingId && e.ClientId == stepId && e.ImageUploadBytes == totalBytes && e.ImageReceivedBytes == totalBytes && e.ImageBlobKey == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(e => e.ImageBlobKey, key)
                    .SetProperty(e => e.ImageWidth, screenshot.Width)
                    .SetProperty(e => e.ImageHeight, screenshot.Height)
                    .SetProperty(e => e.ReceivedUtc, Now),
                cancellationToken);
        if (stored == 0)
        {
            await DeleteBlobAsync(key, cancellationToken);
            return await ChunkStateAsync(recordingId, stepId, totalBytes, cancellationToken);
        }

        await DeletePartsAsync(recordingId, stepId, cancellationToken);
        return new ChunkResult(ChunkOutcome.Accepted, totalBytes, totalBytes, Complete: true);
    }

    private async Task<ChunkResult> ChunkStateAsync(Guid recordingId, Guid stepId, long totalBytes, CancellationToken cancellationToken)
    {
        var step = await StepRowAsync(recordingId, stepId, cancellationToken);
        if (step is null || step.ImageUploadBytes != totalBytes)
        {
            return new ChunkResult(ChunkOutcome.UnknownStep, Error: l["Send the step with the size of its screenshot before the screenshot."]);
        }

        var received = step.ImageReceivedBytes ?? 0;
        return new ChunkResult(ChunkOutcome.Accepted, received, totalBytes, Complete: step.ImageBlobKey is not null);
    }

    private Task<RecordingEvent?> StepRowAsync(Guid recordingId, Guid stepId, CancellationToken cancellationToken) =>
        db.RecordingEvents.AsNoTracking().SingleOrDefaultAsync(e => e.RecordingId == recordingId && e.ClientId == stepId, cancellationToken);

    private static UploadResult Stored(RecordingEvent row) =>
        new(UploadOutcome.Stored, Step: new UploadedStep(row.ClientId!.Value, row.Sequence, row.ImageBlobKey is not null, row.ImageUploadBytes, row.ImageReceivedBytes));

    /// <summary>Deletes a step left out of the guide (v1.1 completion), its screenshot first so none is left orphaned.</summary>
    private async Task DeleteStepAsync(Guid recordingId, int sequence, string? imageBlobKey, Guid? stepId, CancellationToken cancellationToken)
    {
        await DeleteBlobAsync(imageBlobKey, cancellationToken);
        if (stepId is { } id)
        {
            await DeletePartsAsync(recordingId, id, cancellationToken);
        }

        await db.RecordingEvents.Where(e => e.RecordingId == recordingId && e.Sequence == sequence).ExecuteDeleteAsync(cancellationToken);
    }

    private async Task DeletePartsAsync(Guid recordingId, Guid stepId, CancellationToken cancellationToken)
    {
        var keys = new List<string>();
        await foreach (var blob in blobs.ListAsync($"{PartsFolder(recordingId)}{stepId:N}/", cancellationToken))
        {
            keys.Add(blob.Key);
        }

        foreach (var key in keys)
        {
            await blobs.DeleteAsync(key, CancellationToken.None);
        }
    }

    /// <summary>Reads exactly <paramref name="length"/> bytes, or returns null when the body is shorter or longer.</summary>
    private static async Task<byte[]?> ReadExactlyAsync(Stream content, long length, CancellationToken cancellationToken)
    {
        var bytes = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = await content.ReadAsync(bytes.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                return null;
            }

            read += count;
        }

        return await content.ReadAsync(new byte[1], cancellationToken) == 0 ? bytes : null;
    }
}
