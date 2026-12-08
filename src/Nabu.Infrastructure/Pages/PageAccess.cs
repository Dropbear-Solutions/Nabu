using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Pages;

/// <summary>PAG-01: a page together with what the current person may do with it.</summary>
public sealed record PageAccess(Core.Pages.Page Page, Guid UserId, WorkspaceRole Role, AccessLevel Level)
{
    public bool CanEdit => Level >= AccessLevel.Edit;

    public bool CanManage => Level >= AccessLevel.Manage;
}
