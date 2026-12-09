using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Pages;

/// <summary>PAG-01: a page together with what the current person may do with it.</summary>
public sealed record PageAccess(Core.Pages.Page Page, Guid UserId, WorkspaceRole Role, AccessLevel Level) : IItemAccess
{
    public ItemRef Item => ItemRef.Page(Page.Id);

    public Guid WorkspaceId => Page.WorkspaceId;

    public Guid FolderId => Page.FolderId;

    public Guid OwnerId => Page.OwnerId;

    public string Title => Page.Title;

    public bool CanComment => Level >= AccessLevel.Comment;

    public bool CanEdit => Level >= AccessLevel.Edit;

    public bool CanManage => Level >= AccessLevel.Manage;
}
