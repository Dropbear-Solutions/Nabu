using Microsoft.EntityFrameworkCore;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// EDT-11 (ADR 0077): what the editor may say about the guides its rows were copied from. A row remembers the guide it
/// came from whoever copied it, so the person editing it now may not be able to read that guide: its title must then
/// never reach them, nor that it still exists.
/// </summary>
public sealed class StepSources(NabuDbContext db, IPermissionService permissions, ApprovalPolicy policy, GuideReaders readers)
{
    /// <summary>
    /// The title, as the person reads it, of each of <paramref name="guideIds"/> they can read in the workspace of the
    /// guide they edit. Left out, so that the editor says only "another guide": a guide they cannot read, one in the
    /// trash or purged, one of another workspace, and one in a folder that requires approvals with nothing published
    /// for them yet (COL-04). Someone who can edit a guide reads its title as it is; everyone else the published one.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, string>> TitlesAsync(GuideAccess access, IEnumerable<Guid> guideIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(guideIds);
        var titles = new Dictionary<Guid, string>();
        var ids = guideIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return titles;
        }

        var levels = await permissions.GetGuideLevelsAsync(access.UserId, ids, cancellationToken);
        var readable = levels.Where(p => p.Value.Level >= AccessLevel.View).Select(p => p.Key).ToList();
        if (readable.Count == 0)
        {
            return titles;
        }

        var workspaceId = access.Guide.WorkspaceId;
        var guides = await db.Guides.AsNoTracking()
            .Where(g => readable.Contains(g.Id) && g.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        var required = await policy.RequiredForFoldersAsync([.. guides.Select(g => g.FolderId)], cancellationToken);
        foreach (var guide in guides)
        {
            if (levels[guide.Id].Level >= AccessLevel.Edit || required.GetValueOrDefault(guide.FolderId) == 0)
            {
                titles[guide.Id] = guide.Title;
            }
            else if (await readers.PublishedAsync(guide, cancellationToken) is { } published)
            {
                titles[guide.Id] = published.Title;
            }
        }

        return titles;
    }
}
