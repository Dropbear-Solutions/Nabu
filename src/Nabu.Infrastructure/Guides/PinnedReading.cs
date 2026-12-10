using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// COL-04 (ADR 0058, amended 2026-12-10): which version of the items of a list a person reads, for search. In the
/// <see cref="Folders"/> under one that requires approvals, the items in <see cref="Editable"/> (the person can edit
/// them) are read as they are, and every other one in its published version; elsewhere every item is read as it is.
/// Both are lists SQL filters on (NFR-03, ADR 0070): the folders are few and found first, the editable items a query.
/// </summary>
internal sealed record PinnedReading(List<Guid> Folders, IQueryable<Guid> Editable)
{
    /// <summary>The folders of the workspace under one that requires approvals (or that requires them itself).</summary>
    public static Task<List<Guid>> FoldersAsync(NabuDbContext db, Guid workspaceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Folders.AsNoTracking()
            .Where(f => f.WorkspaceId == workspaceId && db.Folders.Any(p => p.WorkspaceId == workspaceId && p.RequiredApprovals > 0 && f.Path.StartsWith(p.Path)))
            .Select(f => f.Id)
            .ToListAsync(cancellationToken);
    }
}
