using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Pages;

/// <summary>A page's version as the history lists it.</summary>
public sealed record PageVersionSummary(int Number, GuideVersionKind Kind, string? Name, Guid? AuthorId, string? AuthorName, DateTime CreatedUtc, string Title, int BlockCount, int? RestoredNumber);

/// <summary>What a restore did; <see cref="Number"/> is the version it made.</summary>
public sealed record PageRestoreResult(StepOutcome Outcome, string? Error = null, int? Number = null);

/// <summary>
/// EDT-12 for pages (ADR 0074, as ADR 0057 for guides): versions of a page. A version is the page's title and blocks
/// as JSON, gzip-compressed, and it shares the page's stored files (<see cref="PageVersionFile"/>) rather than copying
/// them. Nabu keeps one once editing has been quiet for <see cref="VersionService.QuietPeriod"/>, before the first
/// change of a page that has none, when the page is published, when someone saves one with a name, and around a
/// restore. The kinds, the quiet period and the retention are the guides'.
/// </summary>
public sealed class PageVersionService(NabuDbContext db, IDomainEvents events, TimeProvider time, IStringLocalizer l, ILogger<PageVersionService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 16,
    };

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The page as it is now; null when it does not exist.</summary>
    public async Task<PageSnapshot?> SnapshotAsync(Guid pageId, CancellationToken cancellationToken)
    {
        var page = await db.Pages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == pageId, cancellationToken);
        if (page is null)
        {
            return null;
        }

        var blocks = await db.PageBlocks.AsNoTracking().Where(b => b.PageId == pageId).OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedUtc).ToListAsync(cancellationToken);
        return PageSnapshot.Of(page, blocks);
    }

    public static (byte[] Compressed, byte[] Hash) Write(PageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(json);
        }

        return (buffer.ToArray(), SHA256.HashData(json));
    }

    public static PageSnapshot Read(byte[] compressed)
    {
        ArgumentNullException.ThrowIfNull(compressed);
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<PageSnapshot>(gzip, Json) ?? throw new InvalidDataException("The version is empty.");
    }

    /// <summary>
    /// Keeps the page as it is now. Null when it does not exist, or for an automatic version, when it is empty or equal
    /// to its latest version.
    /// </summary>
    public async Task<PageVersion?> CreateAsync(Guid pageId, GuideVersionKind kind, string? name, Guid? authorId, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(pageId, cancellationToken);
        return snapshot is null ? null : await CreateAsync(pageId, kind, name, authorId, null, snapshot, null, cancellationToken);
    }

    /// <summary>
    /// The automatic version once a page's editing has gone quiet, unless the page is as its latest version keeps it.
    /// Its making is announced, in the same transaction, as <see cref="PageUpdated"/> with <c>blocks</c> (EXT-03).
    /// </summary>
    public async Task<PageVersion?> CreateAutomaticAsync(Guid pageId, Guid? editorId, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(pageId, cancellationToken);
        var workspaceId = await db.Pages.AsNoTracking().Where(p => p.Id == pageId).Select(p => (Guid?)p.WorkspaceId).SingleOrDefaultAsync(cancellationToken);
        return snapshot is null || workspaceId is null
            ? null
            : await CreateAsync(pageId, GuideVersionKind.Automatic, null, editorId, null, snapshot, _ =>
                events.Raise(new PageUpdated(pageId, snapshot.Title, ["blocks"]) { WorkspaceId = workspaceId, ActorUserId = editorId }), cancellationToken);
    }

    /// <summary>
    /// Before the first change to a page that has no version yet (one made before versions existed, or imported), keeps
    /// how it was, so its history starts from there. Made in a unit of work of its own; call it outside any transaction.
    /// </summary>
    public async Task EnsureBaselineAsync(Guid pageId, IServiceScopeFactory scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (await db.PageVersions.AnyAsync(v => v.PageId == pageId, cancellationToken))
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PageVersionService>().CreateAsync(pageId, GuideVersionKind.Automatic, null, null, cancellationToken);
        }
#pragma warning disable CA1031 // The person's change matters more than the starting point of its history.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            logger.LogWarning(ex, "The version of page {PageId} before its first change could not be kept; its history starts after the change.", pageId);
        }
    }

    private async Task<PageVersion?> CreateAsync(
        Guid pageId,
        GuideVersionKind kind,
        string? name,
        Guid? authorId,
        int? restoredNumber,
        PageSnapshot snapshot,
        Action<PageVersion>? announce,
        CancellationToken cancellationToken)
    {
        if (kind == GuideVersionKind.Automatic && snapshot.Blocks.Count == 0)
        {
            return null;
        }

        var (data, hash) = Write(snapshot);
        for (var attempt = 1; ; attempt++)
        {
            var latest = await LatestAsync(pageId, cancellationToken);
            if (kind == GuideVersionKind.Automatic && latest is not null && latest.ContentHash.AsSpan().SequenceEqual(hash))
            {
                return null;
            }

            var version = Add(pageId, (latest?.Number ?? 0) + 1, kind, name, authorId, restoredNumber, snapshot, data, hash);
            announce?.Invoke(version);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Version {Number} ({Kind}) of page {PageId} kept.", version.Number, kind, pageId);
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

    private Task<Latest?> LatestAsync(Guid pageId, CancellationToken cancellationToken) =>
        db.PageVersions.AsNoTracking()
            .Where(v => v.PageId == pageId)
            .OrderByDescending(v => v.Number)
            .Select(v => new Latest(v.Number, v.ContentHash))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Stages a version and the files it shows (ADR 0027: they stay stored while it lists them).</summary>
    private PageVersion Add(Guid pageId, int number, GuideVersionKind kind, string? name, Guid? authorId, int? restoredNumber, PageSnapshot snapshot, byte[] data, byte[] hash)
    {
        var version = new PageVersion
        {
            PageId = pageId,
            Number = number,
            Kind = kind,
            Name = name,
            AuthorId = authorId,
            CreatedUtc = Now,
            Title = snapshot.Title,
            BlockCount = snapshot.Blocks.Count,
            Snapshot = data,
            ContentHash = hash,
            RestoredNumber = restoredNumber,
        };
        db.PageVersions.Add(version);
        db.PageVersionFiles.AddRange(snapshot.FileKeys.Select(key => new PageVersionFile { VersionId = version.Id, PageId = pageId, FileKey = key }));
        return version;
    }

    /// <summary>
    /// COL-04 (ADR 0074): when a folder starts to require approvals, a page its readers could see stays as they saw it:
    /// its current state becomes its published version. Nothing when it has one already.
    /// </summary>
    public async Task<PageVersion?> PublishCurrentAsync(Guid pageId, CancellationToken cancellationToken)
    {
        if (!await db.Pages.AnyAsync(p => p.Id == pageId && p.DeletedUtc == null && p.PublishedVersionNumber == null, cancellationToken))
        {
            return null;
        }

        var version = await CreateAsync(pageId, GuideVersionKind.Published, null, null, cancellationToken);
        if (version is not null)
        {
            var now = Now;
            await db.Pages.Where(p => p.Id == pageId && p.PublishedVersionNumber == null)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.PublishedVersionNumber, version.Number).SetProperty(p => p.PublishedUtc, now), cancellationToken);

            // ADR 0074 (as ADR 0058, amended 2026-12-10): its readers search its published words.
            await PublishedSearchTexts.WritePageAsync(db, pageId, version.Number, PublishedSearchTexts.Of(Read(version.Snapshot)), cancellationToken);
        }

        return version;
    }

    /// <summary>The page's versions, newest first.</summary>
    public async Task<IReadOnlyList<PageVersionSummary>> ListAsync(Guid pageId, CancellationToken cancellationToken) =>
        await (from v in db.PageVersions.AsNoTracking()
               where v.PageId == pageId
               orderby v.Number descending
               join u in db.Users on v.AuthorId equals u.Id into authors
               from a in authors.DefaultIfEmpty()
               select new PageVersionSummary(v.Number, v.Kind, v.Name, v.AuthorId, a == null ? null : a.DisplayName, v.CreatedUtc, v.Title, v.BlockCount, v.RestoredNumber))
            .ToListAsync(cancellationToken);

    /// <summary>Version <paramref name="number"/> of the page; null when there is none.</summary>
    public async Task<PageSnapshot?> ReadAsync(Guid pageId, int number, CancellationToken cancellationToken)
    {
        var data = await db.PageVersions.AsNoTracking()
            .Where(v => v.PageId == pageId && v.Number == number)
            .Select(v => v.Snapshot)
            .SingleOrDefaultAsync(cancellationToken);
        return data is null ? null : Read(data);
    }

    /// <summary>
    /// EDT-12 for pages (ADR 0074, amended 2026-12-09): compares version <paramref name="number"/> with version
    /// <paramref name="other"/>, or with the page as it is now when that is null. Null when either is missing.
    /// </summary>
    public async Task<PageVersionDiff?> CompareAsync(Guid pageId, int number, int? other, CancellationToken cancellationToken)
    {
        if (await ReadAsync(pageId, number, cancellationToken) is not { } before)
        {
            return null;
        }

        var after = other is { } newer ? await ReadAsync(pageId, newer, cancellationToken) : await SnapshotAsync(pageId, cancellationToken);
        return after is null ? null : PageComparer.Compare(before, after);
    }

    /// <summary>
    /// A block of version <paramref name="number"/>, as a block nobody saves (a comparison shows its image); null when
    /// the version or the block is missing.
    /// </summary>
    public async Task<PageBlock?> BlockAsync(Guid pageId, int number, Guid blockId, CancellationToken cancellationToken) =>
        (await ReadAsync(pageId, number, cancellationToken))?.ToBlocks(pageId, DateTime.UnixEpoch, keepIds: true).FirstOrDefault(b => b.Id == blockId);

    /// <summary>
    /// EDT-12: keeps the page as it is now, under a name or without one (a blank name), as a named version: the history
    /// keeps those for good.
    /// </summary>
    public async Task<PageVersion?> SaveNamedAsync(PageAccess access, string? name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var version = await CreateAsync(access.Page.Id, GuideVersionKind.Named, VersionService.OptionalNameOf(name), access.UserId, cancellationToken);
        if (version is not null)
        {
            events.Raise(new PageVersionSaved(access.Page.Id, access.Page.Title, version.Number, version.Name) { WorkspaceId = access.Page.WorkspaceId, ActorUserId = access.UserId });
            await db.SaveChangesAsync(cancellationToken);
        }

        return version;
    }

    /// <summary>EDT-12: names a version; an automatic one becomes a named one. False when there is no such version.</summary>
    public async Task<bool> RenameAsync(Guid pageId, int number, string name, CancellationToken cancellationToken)
    {
        var clean = VersionService.NameOf(name);
        return await db.PageVersions.Where(v => v.PageId == pageId && v.Number == number)
            .ExecuteUpdateAsync(
                set => set.SetProperty(v => v.Name, clean)
                    .SetProperty(v => v.Kind, v => v.Kind == GuideVersionKind.Automatic ? GuideVersionKind.Named : v.Kind),
                cancellationToken) > 0;
    }

    /// <summary>
    /// EDT-12: puts the page back as version <paramref name="number"/> keeps it: its title and blocks, in their order,
    /// with the files they showed. The page as it was is kept first (unless its latest version holds it already), and
    /// the restored state is kept as a version of its own. One transaction: a change made by someone else since the
    /// page was read fails the restore, and nothing is saved.
    /// </summary>
    public async Task<PageRestoreResult> RestoreAsync(PageAccess access, int number, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return new PageRestoreResult(StepOutcome.Invalid, l["You cannot edit this page."]);
        }

        var page = access.Page;
        var target = await ReadAsync(page.Id, number, cancellationToken);
        if (target is null)
        {
            return new PageRestoreResult(StepOutcome.NotFound);
        }

        var existing = await db.PageBlocks.Where(b => b.PageId == page.Id).ToDictionaryAsync(b => b.Id, cancellationToken);
        if (db.Entry(page).State == EntityState.Detached)
        {
            db.Pages.Attach(page);
        }

        var current = PageSnapshot.Of(page, existing.Values.OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedUtc));
        var (data, hash) = Write(current);
        var latest = await LatestAsync(page.Id, cancellationToken);
        PageVersion? before = null;
        var next = (latest?.Number ?? 0) + 1;
        if (latest is null || !latest.ContentHash.AsSpan().SequenceEqual(hash))
        {
            before = Add(page.Id, next++, GuideVersionKind.BeforeRestore, null, access.UserId, number, current, data, hash);
        }

        var now = Now;
        var kept = new HashSet<Guid>();
        foreach (var restored in target.ToBlocks(page.Id, now, keepIds: true))
        {
            if (restored.Id is var id && existing.TryGetValue(id, out var block))
            {
                block.SortOrder = restored.SortOrder;
                block.Kind = restored.Kind;
                block.Html = restored.Html;
                block.Text = restored.Text;
                block.Level = restored.Level;
                block.GuideId = restored.GuideId;
                block.GuideVersionNumber = restored.GuideVersionNumber;
                block.CalloutStyle = restored.CalloutStyle;
                block.VideoProvider = restored.VideoProvider;
                block.VideoId = restored.VideoId;
                block.FileKey = restored.FileKey;
                block.FileName = restored.FileName;
                block.ContentType = restored.ContentType;
                block.FileSize = restored.FileSize;
                block.Width = restored.Width;
                block.Height = restored.Height;
                block.UpdatedUtc = now;
                kept.Add(id);
            }
            else
            {
                db.PageBlocks.Add(restored);
                kept.Add(restored.Id);
            }
        }

        db.PageBlocks.RemoveRange(existing.Values.Where(b => !kept.Contains(b.Id)));
        page.Title = target.Title;
        page.UpdatedUtc = now;
        var (restoredData, restoredHash) = Write(target);
        var after = Add(page.Id, next, GuideVersionKind.Restored, null, access.UserId, number, target, restoredData, restoredHash);
        events.Raise(new PageVersionRestored(page.Id, page.Title, number, before?.Number) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Someone changed the page, or a version was made, since it was read: nothing was saved.
            db.ChangeTracker.Clear();
            return new PageRestoreResult(StepOutcome.Conflict, l["Someone else changed this page in the meantime. Try again."]);
        }

        logger.LogInformation("Version {Number} of page {PageId} restored by {UserId} as version {Restored}.", number, page.Id, access.UserId, after.Number);
        return new PageRestoreResult(StepOutcome.Saved, Number: after.Number);
    }
}
