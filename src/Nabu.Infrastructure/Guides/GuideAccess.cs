using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Guides;

/// <summary>A guide together with what the current person may do with it (from <see cref="Permissions.IPermissionService"/>).</summary>
public sealed record GuideAccess(Guide Guide, Guid UserId, WorkspaceRole Role, AccessLevel Level)
{
    public bool CanComment => Level >= AccessLevel.Comment;

    public bool CanEdit => Level >= AccessLevel.Edit;

    public bool CanManage => Level >= AccessLevel.Manage;
}
