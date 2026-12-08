using Microsoft.EntityFrameworkCore;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Storage;

/// <summary>
/// ADR 0027: stores immutable content (step screenshots) under its SHA-256, so identical images are stored once and
/// shared by every step, copy and (later) version that shows them.
/// <para>
/// The order matters and is what makes sharing safe: the blob's registration (<see cref="StoredBlob"/>) is created or
/// renewed first, then the file is written if missing, and only then may a row refer to the key. The clean-up deletes
/// a file only while it holds a lock on the registration and only after nothing has referred to it for a grace
/// period, so a file being stored again either waits for the deletion to finish (and then writes the file again) or
/// stops it.
/// </para>
/// </summary>
public sealed class ContentStore(NabuDbContext db, IBlobStore blobs, TimeProvider time)
{
    /// <summary>Stores <paramref name="data"/> (if not stored yet) and returns its content address.</summary>
    public async Task<string> StoreAsync(byte[] data, string extension, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        var key = BlobKeys.ForContent(data, extension);
        await ClaimAsync(key, data.LongLength, cancellationToken);
        if (!await blobs.ExistsAsync(key, cancellationToken))
        {
            using var content = new MemoryStream(data, writable: false);
            await blobs.PutAsync(key, content, cancellationToken);
        }

        return key;
    }

    /// <summary>Registers <paramref name="key"/>, or renews its registration, so the clean-up leaves it alone.</summary>
    private Task<int> ClaimAsync(string key, long length, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;

        // HOLDLOCK: a clean-up deleting this key holds its row (or the gap where it was) until it has deleted the file,
        // so this waits for it, and the file is then written again below.
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            MERGE [Blobs] WITH (HOLDLOCK) AS t
            USING (SELECT {key} AS [Key]) AS s ON t.[Key] = s.[Key]
            WHEN MATCHED THEN UPDATE SET [OrphanedUtc] = NULL
            WHEN NOT MATCHED THEN INSERT ([Key], [Length], [CreatedUtc], [OrphanedUtc]) VALUES ({key}, {length}, {now}, NULL);
            """,
            cancellationToken);
    }
}
