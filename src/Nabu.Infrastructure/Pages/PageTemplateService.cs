using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Common;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Pages;

/// <summary>PAG-05: a template of the workspace, as members choose it and admins manage it.</summary>
public sealed record WorkspaceTemplateItem(Guid Id, string Name, string Description, int Blocks, string? CreatedByName, DateTime CreatedUtc);

/// <summary>
/// PAG-05 (ADR 0074): page templates of the workspace's own. An admin saves any page they can see as a template, which
/// keeps a copy of its blocks as they are then (sharing the page's stored files); every member sees the workspace's
/// templates next to the built-in ones when making a page (<see cref="PageService.CreateAsync"/>); admins delete them.
/// </summary>
public sealed class PageTemplateService(NabuDbContext db, TimeProvider time, IStringLocalizer l, ILogger<PageTemplateService> logger)
{
    public async Task<IReadOnlyList<WorkspaceTemplateItem>> ListAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var rows = await (from t in db.WorkspacePageTemplates.AsNoTracking()
                          where t.WorkspaceId == workspaceId
                          join u in db.Users on t.CreatedById equals u.Id into creators
                          from u in creators.DefaultIfEmpty()
                          orderby t.Name, t.Id
                          select new { t.Id, t.Name, t.Description, t.Content, CreatedByName = u == null ? null : u.DisplayName, t.CreatedUtc })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => new WorkspaceTemplateItem(r.Id, r.Name, r.Description, PageSnapshot.FromJson(r.Content)?.Blocks.Count ?? 0, r.CreatedByName, r.CreatedUtc))];
    }

    /// <summary>PAG-05: saves the page as a template of its workspace (admins only; they must be able to see the page).</summary>
    public async Task<OperationResult<WorkspacePageTemplate>> SaveAsync(PageAccess access, string? name, string? description, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!WorkspacePermissions.CanManageSettings(access.Role) || access.Level < AccessLevel.View)
        {
            return OperationResult<WorkspacePageTemplate>.Fail(l["Only admins can save pages as templates."]);
        }

        if (Clean(string.IsNullOrWhiteSpace(name) ? access.Page.Title : name, WorkspacePageTemplate.NameMaxLength) is not { } cleanName)
        {
            return OperationResult<WorkspacePageTemplate>.Fail(l["Enter a name of up to {0} characters.", WorkspacePageTemplate.NameMaxLength]);
        }

        if (Clean(description, WorkspacePageTemplate.DescriptionMaxLength, allowEmpty: true) is not { } cleanDescription)
        {
            return OperationResult<WorkspacePageTemplate>.Fail(l["Enter a description of up to {0} characters.", WorkspacePageTemplate.DescriptionMaxLength]);
        }

        var workspaceId = access.Page.WorkspaceId;
        if (await db.WorkspacePageTemplates.CountAsync(t => t.WorkspaceId == workspaceId, cancellationToken) >= WorkspacePageTemplate.MaxPerWorkspace)
        {
            return OperationResult<WorkspacePageTemplate>.Fail(l["This workspace already has {0} templates. Delete one first.", WorkspacePageTemplate.MaxPerWorkspace]);
        }

        var blocks = await db.PageBlocks.AsNoTracking().Where(b => b.PageId == access.Page.Id).ToListAsync(cancellationToken);
        var snapshot = PageSnapshot.Of(access.Page, blocks);
        var template = new WorkspacePageTemplate
        {
            WorkspaceId = workspaceId,
            Name = cleanName,
            Description = cleanDescription,
            Content = snapshot.ToJson(),
            CreatedById = access.UserId,
            CreatedUtc = time.GetUtcNow().UtcDateTime,
        };
        db.WorkspacePageTemplates.Add(template);
        db.WorkspacePageTemplateFiles.AddRange(snapshot.FileKeys.Select(key => new WorkspacePageTemplateFile { TemplateId = template.Id, FileKey = key }));
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Page {PageId} saved as template {TemplateId} of workspace {WorkspaceId} by {UserId}.", access.Page.Id, template.Id, workspaceId, access.UserId);
        return OperationResult<WorkspacePageTemplate>.Ok(template);
    }

    /// <summary>PAG-05: deletes a template of the workspace (admins only). Pages made from it are not changed.</summary>
    public async Task<OperationResult> DeleteAsync(Guid workspaceId, Guid userId, WorkspaceRole role, Guid templateId, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return OperationResult.Fail(l["Only admins can delete templates."]);
        }

        var deleted = await db.WorkspacePageTemplates.Where(t => t.Id == templateId && t.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
        if (deleted == 0)
        {
            return OperationResult.Fail(l["This template no longer exists."]);
        }

        logger.LogInformation("Template {TemplateId} of workspace {WorkspaceId} deleted by {UserId}.", templateId, workspaceId, userId);
        return OperationResult.Ok;
    }

    private static string? Clean(string? text, int maxLength, bool allowEmpty = false)
    {
        var line = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (line.Length == 0 && !allowEmpty) || line.Length > maxLength || line.Any(char.IsControl) ? null : line;
    }
}
