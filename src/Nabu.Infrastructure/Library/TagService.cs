using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Library;

/// <summary>
/// A tag with its colour (one of <see cref="Tag.Colours"/>, or null), and on how many guides and pages it is (for the
/// admin page).
/// </summary>
public sealed record TagView(Guid Id, string Name, int Guides = 0, string? Colour = null, int Pages = 0);

/// <summary>
/// LIB-04: tags label guides and pages (ADR 0074) across folders. Anyone who may edit a guide or a page tags it, and
/// Editors and above make new tags on the way by typing a name that does not exist yet. Admins rename and delete tags.
/// Names are unique in a workspace whatever their case.
/// </summary>
public sealed class TagService(NabuDbContext db, IDomainEvents events, TimeProvider time, IStringLocalizer l)
{
    public const int MaxTagsPerGuide = 20;

    /// <summary>The workspace's tags by name, with how many guides (not in the trash) carry each.</summary>
    public async Task<IReadOnlyList<TagView>> ListAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var tags = await db.Tags.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId)
            .Select(t => new TagView(
                t.Id,
                t.Name,
                db.ItemTags.Count(it => it.TagId == t.Id && it.ItemType == ItemType.Guide && db.Guides.Any(g => g.Id == it.ItemId && g.DeletedUtc == null)),
                t.Colour,
                db.ItemTags.Count(it => it.TagId == t.Id && it.ItemType == ItemType.Page && db.Pages.Any(p => p.Id == it.ItemId && p.DeletedUtc == null))))
            .ToListAsync(cancellationToken);
        return [.. tags.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// The tags someone may see, by name: the workspace's tags, except for a Guest (USR-07), who sees only the tags on
    /// guides shared with them. <paramref name="visible"/> is the guides they can see.
    /// </summary>
    public async Task<IReadOnlyList<TagView>> ListForAsync(Guid workspaceId, WorkspaceRole role, IQueryable<Guide> visible, CancellationToken cancellationToken, IQueryable<Core.Pages.Page>? visiblePages = null)
    {
        ArgumentNullException.ThrowIfNull(visible);
        if (role != WorkspaceRole.Guest)
        {
            return await ListAsync(workspaceId, cancellationToken);
        }

        var pages = visiblePages ?? db.Pages.Where(p => false);
        var tags = await db.Tags.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId && db.ItemTags.Any(it => it.TagId == t.Id
                && ((it.ItemType == ItemType.Guide && visible.Any(g => g.Id == it.ItemId)) || (it.ItemType == ItemType.Page && pages.Any(p => p.Id == it.ItemId)))))
            .Select(t => new TagView(t.Id, t.Name, 0, t.Colour))
            .ToListAsync(cancellationToken);
        return [.. tags.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The tags of many guides at once, by name; guides without tags are left out.</summary>
    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<TagView>>> ForGuidesAsync(IReadOnlyCollection<Guid> guideIds, CancellationToken cancellationToken) =>
        ForItemsAsync(ItemType.Guide, guideIds, cancellationToken);

    /// <summary>The tags of many guides or pages at once, by name; items without tags are left out.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<TagView>>> ForItemsAsync(ItemType type, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<TagView>>();
        }

        var ids = itemIds.Distinct().ToList();
        var rows = await (from it in db.ItemTags.AsNoTracking()
                          join t in db.Tags.AsNoTracking() on it.TagId equals t.Id
                          where it.ItemType == type && ids.Contains(it.ItemId)
                          select new { it.ItemId, t.Id, t.Name, t.Colour })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.ItemId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<TagView>)[.. g.Select(r => new TagView(r.Id, r.Name, Colour: r.Colour)).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)]);
    }

    /// <summary>
    /// Gives a guide exactly these tags (Edit needed). Names that are not tags yet become tags when the person is an
    /// Editor or above; tags are matched whatever the case of the name typed.
    /// </summary>
    public Task<OperationResult<IReadOnlyList<TagView>>> SetGuideTagsAsync(GuideAccess access, IReadOnlyCollection<string> names, CancellationToken cancellationToken) =>
        SetTagsAsync(access, names, cancellationToken);

    /// <summary>
    /// LIB-04 for guides and pages (ADR 0074): gives the item exactly these tags (Edit needed). Names that are not tags
    /// yet become tags when the person is an Editor or above; tags are matched whatever the case of the name typed.
    /// </summary>
    public async Task<OperationResult<IReadOnlyList<TagView>>> SetTagsAsync(IItemAccess access, IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(names);
        if (!access.CanEdit)
        {
            return OperationResult<IReadOnlyList<TagView>>.Fail(access.Item.Type == ItemType.Page
                ? l["You need Edit access to this page to change its tags."]
                : l["You need Edit access to this guide to change its tags."]);
        }

        var wanted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (Tag.Clean(name) is not { } clean)
            {
                return OperationResult<IReadOnlyList<TagView>>.Fail(l["A tag has 1 to {0} characters.", Tag.NameMaxLength]);
            }

            wanted.TryAdd(Tag.Normalize(clean), clean);
        }

        if (wanted.Count > MaxTagsPerGuide)
        {
            return OperationResult<IReadOnlyList<TagView>>.Fail(access.Item.Type == ItemType.Page
                ? l["A page can have at most {0} tags.", MaxTagsPerGuide]
                : l["A guide can have at most {0} tags.", MaxTagsPerGuide]);
        }

        var item = access.Item;
        var workspaceId = access.WorkspaceId;
        for (var attempt = 1; ; attempt++)
        {
            var normalized = wanted.Keys.ToList();
            var tags = await db.Tags.Where(t => t.WorkspaceId == workspaceId && normalized.Contains(t.NormalizedName)).ToListAsync(cancellationToken);
            var missing = wanted.Where(w => tags.All(t => t.NormalizedName != w.Key)).ToList();
            if (missing.Count > 0 && !WorkspacePermissions.CanRecord(access.Role))
            {
                return OperationResult<IReadOnlyList<TagView>>.Fail(l["Only Editors and admins can make new tags."]);
            }

            foreach (var (key, name) in missing)
            {
                var tag = new Tag { WorkspaceId = workspaceId, Name = name, NormalizedName = key, CreatedUtc = time.GetUtcNow().UtcDateTime, CreatedByUserId = access.UserId };
                db.Tags.Add(tag);
                tags.Add(tag);
            }

            var current = await db.ItemTags.Where(it => it.ItemType == item.Type && it.ItemId == item.Id).ToListAsync(cancellationToken);
            var keep = tags.Select(t => t.Id).ToHashSet();
            db.ItemTags.RemoveRange(current.Where(it => !keep.Contains(it.TagId)));
            db.ItemTags.AddRange(keep.Where(id => current.All(it => it.TagId != id)).Select(id => new ItemTag { TagId = id, ItemType = item.Type, ItemId = item.Id }));
            if (db.ChangeTracker.HasChanges())
            {
                events.Raise(item.Type == ItemType.Page
                    ? new PageUpdated(item.Id, access.Title, ["tags"]) { WorkspaceId = workspaceId, ActorUserId = access.UserId }
                    : new GuideUpdated(item.Id, access.Title, ["tags"]) { WorkspaceId = workspaceId, ActorUserId = access.UserId });
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return OperationResult<IReadOnlyList<TagView>>.Ok([.. tags.Select(t => new TagView(t.Id, t.Name, Colour: t.Colour)).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)]);
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Someone made the same tag, or changed this item's tags, at the same moment: look again.
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>LIB-09: adds one tag (made if need be) to a guide or a page, keeping its other tags.</summary>
    public async Task<OperationResult> AddTagAsync(IItemAccess access, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var item = access.Item;
        var current = await db.ItemTags.AsNoTracking()
            .Where(it => it.ItemType == item.Type && it.ItemId == item.Id)
            .Join(db.Tags, it => it.TagId, t => t.Id, (it, t) => t.Name)
            .ToListAsync(cancellationToken);
        var result = await SetTagsAsync(access, [.. current, name], cancellationToken);
        return result.Succeeded ? OperationResult.Ok : OperationResult.Fail(result.Error!);
    }

    /// <summary>Admins rename a tag; it stays on every guide that has it.</summary>
    public async Task<OperationResult> RenameAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, Guid tagId, string? name, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return OperationResult.Fail(l["Only admins can rename or delete tags."]);
        }

        var tag = await db.Tags.SingleOrDefaultAsync(t => t.Id == tagId && t.WorkspaceId == workspaceId, cancellationToken);
        if (tag is null)
        {
            return OperationResult.Fail(l["That tag no longer exists."]);
        }

        if (Tag.Clean(name) is not { } clean)
        {
            return OperationResult.Fail(l["A tag has 1 to {0} characters.", Tag.NameMaxLength]);
        }

        var normalized = Tag.Normalize(clean);
        if (await db.Tags.AnyAsync(t => t.WorkspaceId == workspaceId && t.Id != tagId && t.NormalizedName == normalized, cancellationToken))
        {
            return OperationResult.Fail(l["There is already a tag called {0}.", clean]);
        }

        if (string.Equals(tag.Name, clean, StringComparison.Ordinal))
        {
            return OperationResult.Ok;
        }

        var previous = tag.Name;
        tag.Name = clean;
        tag.NormalizedName = normalized;
        events.Raise(new TagRenamed(tagId, clean, previous) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>LIB-04: admins give a tag one of <see cref="Tag.Colours"/>, or the neutral colour (null).</summary>
    public async Task<OperationResult> SetColourAsync(Guid workspaceId, WorkspaceRole role, Guid tagId, string? colour, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return OperationResult.Fail(l["Only admins can rename or delete tags."]);
        }

        var value = string.IsNullOrWhiteSpace(colour) ? null : colour.Trim().ToLowerInvariant();
        if (value is not null && !Tag.Colours.Contains(value))
        {
            return OperationResult.Fail(l["Choose one of the colours offered."]);
        }

        var updated = await db.Tags.Where(t => t.Id == tagId && t.WorkspaceId == workspaceId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.Colour, value == "grey" ? null : value), cancellationToken);
        return updated == 1 ? OperationResult.Ok : OperationResult.Fail(l["That tag no longer exists."]);
    }

    /// <summary>Admins delete a tag; it comes off every guide.</summary>
    public async Task<OperationResult> DeleteAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, Guid tagId, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return OperationResult.Fail(l["Only admins can rename or delete tags."]);
        }

        var tag = await db.Tags.SingleOrDefaultAsync(t => t.Id == tagId && t.WorkspaceId == workspaceId, cancellationToken);
        if (tag is null)
        {
            return OperationResult.Fail(l["That tag no longer exists."]);
        }

        db.Tags.Remove(tag);
        events.Raise(new TagDeleted(tagId, tag.Name) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        return OperationResult.Ok;
    }
}

/// <summary>LIB-07: a person's favourite guides, listed first in their Favourites view.</summary>
public sealed class FavouriteService(NabuDbContext db, TimeProvider time)
{
    /// <summary>Marks or unmarks a guide or a page the person can see (the caller checked View).</summary>
    public async Task SetAsync(IItemAccess access, bool favourite, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var item = access.Item;
        var existing = await db.Favourites.AnyAsync(f => f.UserId == access.UserId && f.ItemType == item.Type && f.ItemId == item.Id, cancellationToken);
        if (favourite && !existing)
        {
            db.Favourites.Add(new Favourite { UserId = access.UserId, ItemType = item.Type, ItemId = item.Id, CreatedUtc = time.GetUtcNow().UtcDateTime });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Marked twice at the same moment: once is enough.
                db.ChangeTracker.Clear();
            }
        }
        else if (!favourite && existing)
        {
            await db.Favourites.Where(f => f.UserId == access.UserId && f.ItemType == item.Type && f.ItemId == item.Id).ExecuteDeleteAsync(cancellationToken);
        }
    }

    /// <summary>Which of these guides the person marked as favourites.</summary>
    public Task<IReadOnlySet<Guid>> FavouriteGuidesAsync(Guid userId, IReadOnlyCollection<Guid> guideIds, CancellationToken cancellationToken) =>
        FavouritesAsync(userId, ItemType.Guide, guideIds, cancellationToken);

    /// <summary>Which of these guides or pages the person marked as favourites.</summary>
    public async Task<IReadOnlySet<Guid>> FavouritesAsync(Guid userId, ItemType type, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var ids = itemIds.Distinct().ToList();
        return ids.Count == 0
            ? new HashSet<Guid>()
            : (await db.Favourites.AsNoTracking()
                .Where(f => f.UserId == userId && f.ItemType == type && ids.Contains(f.ItemId))
                .Select(f => f.ItemId)
                .ToListAsync(cancellationToken)).ToHashSet();
    }
}
