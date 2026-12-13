using Microsoft.EntityFrameworkCore;
using Nabu.Core.Pages;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Pages;

/// <summary>A page as one person reads it: the page itself, or the version published for its readers (COL-04).</summary>
public sealed record ReadablePage(string Title, DateTime UpdatedUtc, IReadOnlyList<PageBlock> Blocks, int? PublishedNumber);

/// <summary>
/// COL-04 for pages (ADR 0074, the rule of <see cref="GuideReaders"/>): people who can edit a page read the page itself
/// (the draft); in a folder that requires approvals (<see cref="ApprovalPolicy"/>), everyone else reads the version
/// approved last, and nothing at all while none has been. Elsewhere everyone reads the page itself.
/// </summary>
public sealed class PageReaders(NabuDbContext db, ApprovalPolicy policy)
{
    /// <summary>Whether people who cannot edit the page read a published version of it.</summary>
    public async Task<bool> PinnedAsync(Page page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        return await policy.RequiredForFolderAsync(page.FolderId, cancellationToken) > 0;
    }

    /// <summary>The page as the person reads it; null when they get nothing (it waits for its first approval).</summary>
    public async Task<ReadablePage?> ReadAsync(Page page, bool seesDraft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (seesDraft || !await PinnedAsync(page, cancellationToken))
        {
            var blocks = await db.PageBlocks.AsNoTracking()
                .Where(b => b.PageId == page.Id)
                .OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedUtc)
                .ToListAsync(cancellationToken);
            return new ReadablePage(page.Title, page.UpdatedUtc, blocks, null);
        }

        return await PublishedAsync(page, cancellationToken);
    }

    /// <summary>The version published for the page's readers, as blocks nobody saves; null when there is none.</summary>
    public async Task<ReadablePage?> PublishedAsync(Page page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.PublishedVersionNumber is not { } number)
        {
            return null;
        }

        var version = await db.PageVersions.AsNoTracking()
            .Where(v => v.PageId == page.Id && v.Number == number)
            .Select(v => new { v.Snapshot, v.CreatedUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (version is null)
        {
            return null;
        }

        var snapshot = PageVersionService.Read(version.Snapshot);
        var at = page.PublishedUtc ?? version.CreatedUtc;
        return new ReadablePage(snapshot.Title, at, snapshot.ToBlocks(page.Id, at, keepIds: true), number);
    }

    /// <summary>One block as the person reads it (for its file); null when it is not in what they read.</summary>
    public async Task<PageBlock?> BlockAsync(Page page, Guid blockId, bool seesDraft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (seesDraft || !await PinnedAsync(page, cancellationToken))
        {
            return await db.PageBlocks.AsNoTracking().SingleOrDefaultAsync(b => b.Id == blockId && b.PageId == page.Id, cancellationToken);
        }

        return (await PublishedAsync(page, cancellationToken))?.Blocks.FirstOrDefault(b => b.Id == blockId);
    }
}
