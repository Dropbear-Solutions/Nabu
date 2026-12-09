using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Permissions;

/// <summary>
/// ADR 0074: a guide or a page together with what the current person may do with it. Code that works the same way for
/// both (tags, favourites, moving, comments, ownership, share links, analytics) takes this, so pages share the guides'
/// code rather than a copy of it (ADR 0024: they are both items).
/// </summary>
public interface IItemAccess
{
    ItemRef Item { get; }

    Guid WorkspaceId { get; }

    Guid FolderId { get; }

    Guid OwnerId { get; }

    string Title { get; }

    Guid UserId { get; }

    WorkspaceRole Role { get; }

    AccessLevel Level { get; }

    bool CanComment => Level >= AccessLevel.Comment;

    bool CanEdit => Level >= AccessLevel.Edit;

    bool CanManage => Level >= AccessLevel.Manage;
}
