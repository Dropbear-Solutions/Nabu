using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Pages;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// COL-04 (ADR 0058, amended 2026-12-10): writes the published words (<see cref="PublishedSearchTexts"/>) of the guides
/// and pages whose published version has none: those published before the words were kept, and any a failure left
/// out. A batch at a time, each queueing the next with its cursors (null once that kind is done), so the work survives
/// restarts and never holds a long transaction. Until a guide's words are written its readers do not find it by
/// search; they never find it by its draft's words.
/// </summary>
public sealed record PublishedSearchTextJob(Guid? GuidesAfter, Guid? PagesAfter) : IJobPayload
{
    public const int BatchSize = 100;

    public static string JobType => "search.published-text";
}

internal sealed class PublishedSearchTextJobHandler(NabuDbContext db, IJobQueue jobs, ILogger<PublishedSearchTextJobHandler> logger) : IJobHandler<PublishedSearchTextJob>
{
    public async Task HandleAsync(PublishedSearchTextJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Guid? guidesNext = null;
        Guid? pagesNext = null;
        var written = 0;
        if (payload.GuidesAfter is { } guidesAfter)
        {
            // Raw SQL: the words are in a table EF does not map, and the cursor compares identifiers as the database orders them.
            var batch = await db.Database.SqlQuery<PublishedVersion>($"""
                SELECT TOP ({PublishedSearchTextJob.BatchSize}) g.[Id], v.[Number], v.[Snapshot]
                FROM [Guides] AS g
                JOIN [GuideVersions] AS v ON v.[GuideId] = g.[Id] AND v.[Number] = g.[PublishedVersionNumber]
                WHERE g.[Id] > {guidesAfter} AND g.[PublishedVersionNumber] IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM [GuidePublishedSearchTexts] AS t WHERE t.[GuideId] = g.[Id] AND t.[VersionNumber] = g.[PublishedVersionNumber])
                ORDER BY g.[Id]
                """).ToListAsync(cancellationToken);
            foreach (var version in batch)
            {
                await PublishedSearchTexts.WriteGuideAsync(db, version.Id, version.Number, Words(version, "guide", s => PublishedSearchTexts.Of(GuideSnapshots.Read(s))), cancellationToken);
            }

            written += batch.Count;
            guidesNext = batch.Count == PublishedSearchTextJob.BatchSize ? batch[^1].Id : null;
        }

        if (payload.PagesAfter is { } pagesAfter)
        {
            var batch = await db.Database.SqlQuery<PublishedVersion>($"""
                SELECT TOP ({PublishedSearchTextJob.BatchSize}) p.[Id], v.[Number], v.[Snapshot]
                FROM [Pages] AS p
                JOIN [PageVersions] AS v ON v.[PageId] = p.[Id] AND v.[Number] = p.[PublishedVersionNumber]
                WHERE p.[Id] > {pagesAfter} AND p.[PublishedVersionNumber] IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM [PagePublishedSearchTexts] AS t WHERE t.[PageId] = p.[Id] AND t.[VersionNumber] = p.[PublishedVersionNumber])
                ORDER BY p.[Id]
                """).ToListAsync(cancellationToken);
            foreach (var version in batch)
            {
                await PublishedSearchTexts.WritePageAsync(db, version.Id, version.Number, Words(version, "page", s => PublishedSearchTexts.Of(PageVersionService.Read(s))), cancellationToken);
            }

            written += batch.Count;
            pagesNext = batch.Count == PublishedSearchTextJob.BatchSize ? batch[^1].Id : null;
        }

        if (guidesNext is not null || pagesNext is not null)
        {
            jobs.Enqueue(new PublishedSearchTextJob(guidesNext, pagesNext));
            await db.SaveChangesAsync(cancellationToken);
        }

        if (written > 0)
        {
            logger.LogInformation("Wrote the search words of {Count} published versions.", written);
        }
    }

    /// <summary>The version's words; none for a version this server cannot read, so it is not tried again and again.</summary>
    private string Words(PublishedVersion version, string kind, Func<byte[], string> read)
    {
        try
        {
            return read(version.Snapshot);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "Version {Number} of {Kind} {Id} cannot be read; its readers will not find it by search.", version.Number, kind, version.Id);
            return string.Empty;
        }
    }

    private sealed record PublishedVersion(Guid Id, int Number, byte[] Snapshot);
}

/// <summary>
/// Queues <see cref="PublishedSearchTextJob"/> when a published version has no search words and no such job is waiting:
/// at start-up, so an upgrade fills them for the versions published before, and hourly, in case a batch failed.
/// </summary>
public sealed class PublishedSearchTextScheduler(NabuDbContext db, IJobQueue jobs, ILogger<PublishedSearchTextScheduler> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // The filtered indexes on PublishedVersionNumber keep this to the few guides and pages that have a published version.
        var missing = await db.Database.SqlQuery<int>($"""
            SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM [Guides] AS g
                    WHERE g.[PublishedVersionNumber] IS NOT NULL
                        AND NOT EXISTS (SELECT 1 FROM [GuidePublishedSearchTexts] AS t WHERE t.[GuideId] = g.[Id] AND t.[VersionNumber] = g.[PublishedVersionNumber])
                        AND EXISTS (SELECT 1 FROM [GuideVersions] AS v WHERE v.[GuideId] = g.[Id] AND v.[Number] = g.[PublishedVersionNumber]))
                OR EXISTS (
                    SELECT 1 FROM [Pages] AS p
                    WHERE p.[PublishedVersionNumber] IS NOT NULL
                        AND NOT EXISTS (SELECT 1 FROM [PagePublishedSearchTexts] AS t WHERE t.[PageId] = p.[Id] AND t.[VersionNumber] = p.[PublishedVersionNumber])
                        AND EXISTS (SELECT 1 FROM [PageVersions] AS v WHERE v.[PageId] = p.[Id] AND v.[Number] = p.[PublishedVersionNumber]))
                THEN 1 ELSE 0 END AS [Value]
            """).SingleAsync(cancellationToken);
        if (missing == 0 || await db.Jobs.AnyAsync(j => j.Type == PublishedSearchTextJob.JobType && (j.Status == JobStatus.Pending || j.Status == JobStatus.Running), cancellationToken))
        {
            return;
        }

        jobs.Enqueue(new PublishedSearchTextJob(Guid.Empty, Guid.Empty));
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Some published versions have no search words yet; writing them in the background.");
    }
}
