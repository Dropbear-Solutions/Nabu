using Microsoft.EntityFrameworkCore;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Recordings;

/// <summary>Clean-up of uploaded recording events.</summary>
internal static class RecordingStorage
{
    /// <summary>
    /// Deletes a recording's uploaded events, their screenshots and the chunks of any screenshot still arriving (blobs
    /// first, so none are left orphaned). Copies a guide made of them are content-addressed and shared (ADR 0027): the
    /// storage clean-up removes those once nothing refers to them.
    /// </summary>
    public static async Task DeleteEventsAsync(NabuDbContext db, IBlobStore blobs, Guid recordingId, CancellationToken cancellationToken)
    {
        var keys = await db.RecordingEvents
            .Where(e => e.RecordingId == recordingId && e.ImageBlobKey != null)
            .Select(e => e.ImageBlobKey!)
            .ToListAsync(cancellationToken);

        // NFR-07 (ADR 0045): chunks of screenshots that never finished arriving.
        await foreach (var part in blobs.ListAsync(RecordingService.PartsFolder(recordingId), cancellationToken))
        {
            keys.Add(part.Key);
        }

        foreach (var key in keys)
        {
            await blobs.DeleteAsync(key, cancellationToken);
        }

        await db.RecordingEvents.Where(e => e.RecordingId == recordingId).ExecuteDeleteAsync(cancellationToken);
    }
}
