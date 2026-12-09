using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Library;

/// <summary>Tells the person who started a bulk action how it is getting on (the web app pushes it over SignalR).</summary>
public interface IBulkActionNotifier
{
    Task BulkActionChangedAsync(BulkAction action, CancellationToken cancellationToken);
}

internal sealed class NullBulkActionNotifier : IBulkActionNotifier
{
    public Task BulkActionChangedAsync(BulkAction action, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>What a person asks a bulk action to do. Only the fields its <see cref="Action"/> needs are read.</summary>
public sealed record BulkActionRequest(
    BulkActionKind? Action,
    IReadOnlyCollection<Guid>? GuideIds,
    Guid? FolderId = null,
    string? Tag = null,
    Guid? UserId = null,
    SharePermission? Permission = null,
    ExportFormat? Format = null,
    IReadOnlyCollection<Guid>? PageIds = null,
    Guid? TeamId = null,
    AccessLevel? Level = null,
    IReadOnlyCollection<Guid>? FolderIds = null);

/// <summary>The bulk action that was queued, or why it was refused (<see cref="Field"/> names the request field).</summary>
public sealed record BulkActionRequestResult(BulkAction? Action, string? Error = null, string? Field = null, bool AlreadyRunning = false);

/// <summary>
/// A guide (or, ADR 0074, a page; or, LIB-09, a folder) a bulk action skipped. <see cref="Title"/> is null when the
/// person cannot see it (now).
/// </summary>
public sealed record SkippedGuide(Guid GuideId, string? Title, string Reason, ItemType Type = ItemType.Guide);

/// <summary>
/// LIB-09 (ADR 0032): bulk actions. A person asks for one action (move, tag, delete, share, unshare, export, or give or
/// remove access) on up to <see cref="BulkAction.MaxGuides"/> guides, pages and (for access only) folders; <see cref="BulkActionJob"/> does it a guide at a time with the same
/// commands as the single actions, which check the person's permission on each guide when its turn comes. A bulk
/// action belongs to the person who asked for it: nobody else can see it, its report or its zip.
/// </summary>
public sealed class BulkActionService(
    NabuDbContext db,
    IPermissionService permissions,
    IJobQueue jobs,
    IDomainEvents events,
    IBlobStore blobs,
    IOptions<ExportOptions> exportOptions,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<BulkActionService> logger)
{
    /// <summary>How many of a person's recent bulk actions are listed.</summary>
    public const int ListSize = 20;

    /// <summary>Stored in English and translated when shown (StoredText in the web project lists it).</summary>
    public const string GenericFailure = "The bulk action stopped before it finished. The guides it had not reached were left as they were.";

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Queues a bulk action. What the action is given (the folder, the tag, the person, the format) is checked now, so a
    /// mistake is reported at once; each guide is checked only when the job reaches it.
    /// </summary>
    public async Task<BulkActionRequestResult> RequestAsync(Guid workspaceId, Guid userId, WorkspaceRole role, BulkActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Action is not { } kind || !Enum.IsDefined(kind))
        {
            return Refused(l["Choose what to do with the guides: move, tag, delete, share, unshare or export."], "action");
        }

        var guideIds = (request.GuideIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();

        // ADR 0074: pages take part in bulk actions as guides do, after the guides.
        var pageIds = (request.PageIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();

        // LIB-09: folders, after the pages, only to give or remove access (USR-05).
        var folderIds = (request.FolderIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (folderIds.Count > 0 && kind is not (BulkActionKind.GiveAccess or BulkActionKind.RemoveAccess))
        {
            return Refused(l["Only access can be changed on many folders at once."], "folderIds");
        }

        var total = guideIds.Count + pageIds.Count + folderIds.Count;
        if (total == 0)
        {
            return Refused(l["Choose at least one guide."], "guideIds");
        }

        if (total > BulkAction.MaxGuides)
        {
            return Refused(l["Choose at most {0} guides at a time.", BulkAction.MaxGuides], "guideIds");
        }

        var now = Now;
        var action = new BulkAction { WorkspaceId = workspaceId, RequestedByUserId = userId, Action = kind, Total = total, CreatedUtc = now, UpdatedUtc = now };
        if (await CheckParametersAsync(action, request, role, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (await db.BulkActions.AnyAsync(a => a.RequestedByUserId == userId && (a.Status == BulkActionStatus.Queued || a.Status == BulkActionStatus.Running), cancellationToken))
        {
            return AlreadyRunning();
        }

        db.BulkActions.Add(action);
        db.BulkActionItems.AddRange(guideIds.Select((id, position) => new BulkActionItem { BulkActionId = action.Id, Position = position, GuideId = id }));
        db.BulkActionItems.AddRange(pageIds.Select((id, position) => new BulkActionItem { BulkActionId = action.Id, Position = guideIds.Count + position, ItemType = ItemType.Page, GuideId = id }));
        db.BulkActionItems.AddRange(folderIds.Select((id, position) => new BulkActionItem { BulkActionId = action.Id, Position = guideIds.Count + pageIds.Count + position, ItemType = ItemType.Folder, GuideId = id }));
        jobs.Enqueue(new BulkActionJob(action.Id, From: 0));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Another request of the same person started one at the same moment (IX_BulkActions_RequestedByUserId_Active).
            db.ChangeTracker.Clear();
            return AlreadyRunning();
        }

        logger.LogInformation("Bulk action {BulkActionId} ({Action} on {Count} guides, {Pages} pages and {Folders} folders) queued by {UserId}.", action.Id, kind, guideIds.Count, pageIds.Count, folderIds.Count, userId);
        return new BulkActionRequestResult(action);
    }

    /// <summary>
    /// A bulk action the person asked for in this workspace that has not expired; null (answer 404) for anyone else's,
    /// whoever they are, and for one that does not exist.
    /// </summary>
    public Task<BulkAction?> FindAsync(Guid workspaceId, Guid userId, Guid bulkActionId, CancellationToken cancellationToken)
    {
        var now = Now;
        return db.BulkActions.AsNoTracking().SingleOrDefaultAsync(
            a => a.Id == bulkActionId && a.RequestedByUserId == userId && a.WorkspaceId == workspaceId && (a.ExpiresUtc == null || a.ExpiresUtc > now),
            cancellationToken);
    }

    /// <summary>The person's bulk actions in this workspace that have not expired, newest first.</summary>
    public async Task<IReadOnlyList<BulkAction>> ListAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        var now = Now;
        return await db.BulkActions.AsNoTracking()
            .Where(a => a.RequestedByUserId == userId && a.WorkspaceId == workspaceId && (a.ExpiresUtc == null || a.ExpiresUtc > now))
            .OrderByDescending(a => a.CreatedUtc)
            .Take(ListSize)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The report: every guide skipped so far, in the order asked for, with why. A guide's title is shown only while the
    /// person can still see the guide; for one they cannot see (now), the reason is "not found", whatever it was.
    /// </summary>
    public async Task<IReadOnlyList<SkippedGuide>> SkippedAsync(BulkAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        var items = await db.BulkActionItems.AsNoTracking()
            .Where(i => i.BulkActionId == action.Id && i.Outcome == BulkItemOutcome.Skipped)
            .OrderBy(i => i.Position)
            .Select(i => new { i.GuideId, i.ItemType, i.Reason })
            .ToListAsync(cancellationToken);
        if (items.Count == 0)
        {
            return [];
        }

        var titles = await VisibleTitlesAsync(action, [.. items.Where(i => i.ItemType == ItemType.Guide).Select(i => i.GuideId).Distinct()], cancellationToken);
        var pageTitles = await VisiblePageTitlesAsync(action, [.. items.Where(i => i.ItemType == ItemType.Page).Select(i => i.GuideId).Distinct()], cancellationToken);
        var folderNames = await VisibleFolderNamesAsync(action, [.. items.Where(i => i.ItemType == ItemType.Folder).Select(i => i.GuideId).Distinct()], cancellationToken);
        var notFound = l["The guide was not found."].Value;
        var pageNotFound = l["The page was not found."].Value;
        var folderNotFound = l["The folder was not found."].Value;
        return [.. items.Select(i => i.ItemType switch
        {
            ItemType.Page => pageTitles.TryGetValue(i.GuideId, out var pageTitle)
                ? new SkippedGuide(i.GuideId, pageTitle, i.Reason ?? pageNotFound, ItemType.Page)
                : new SkippedGuide(i.GuideId, null, pageNotFound, ItemType.Page),
            ItemType.Folder => folderNames.TryGetValue(i.GuideId, out var folderName)
                ? new SkippedGuide(i.GuideId, folderName, i.Reason ?? folderNotFound, ItemType.Folder)
                : new SkippedGuide(i.GuideId, null, folderNotFound, ItemType.Folder),
            _ => titles.TryGetValue(i.GuideId, out var title)
                ? new SkippedGuide(i.GuideId, title, i.Reason ?? notFound)
                : new SkippedGuide(i.GuideId, null, notFound),
        })];
    }

    /// <summary>
    /// Whether the zip of a completed export can be downloaded: it has not expired, and, as for a single export
    /// (SEC-15), the person can still read every guide and page in it (ADR 0074), and every guide shown on those pages
    /// (WP-1.1, LIB-09).
    /// </summary>
    public async Task<bool> CanDownloadAsync(BulkAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action is not { Status: BulkActionStatus.Completed, BlobKey: not null, ExpiresUtc: { } expires } || expires <= Now)
        {
            return false;
        }

        var exported = await db.BulkActionItems.AsNoTracking()
            .Where(i => i.BulkActionId == action.Id && i.Outcome == BulkItemOutcome.Done)
            .Select(i => new { i.GuideId, i.ItemType, i.EmbeddedGuideIds })
            .ToListAsync(cancellationToken);
        var pages = exported.Where(i => i.ItemType == ItemType.Page).Select(i => i.GuideId).ToList();
        var guides = exported.Where(i => i.ItemType == ItemType.Guide).Select(i => i.GuideId)
            .Concat(exported.SelectMany(i => ExportFile.SplitGuideIds(i.EmbeddedGuideIds)))
            .Distinct()
            .ToList();
        return await CanReadAllAsync(permissions, action.RequestedByUserId, guides, pages, cancellationToken);
    }

    /// <summary>
    /// WP-1.1: whether <paramref name="userId"/> can still read every one of <paramref name="guideIds"/> and
    /// <paramref name="pageIds"/>, for serving an export that holds them.
    /// </summary>
    internal static async Task<bool> CanReadAllAsync(IPermissionService permissions, Guid userId, IReadOnlyCollection<Guid> guideIds, IReadOnlyCollection<Guid> pageIds, CancellationToken cancellationToken)
    {
        if (guideIds.Count > 0)
        {
            var levels = await permissions.GetGuideLevelsAsync(userId, guideIds, cancellationToken);
            if (!guideIds.All(id => levels.GetValueOrDefault(id).Level >= AccessLevel.View))
            {
                return false;
            }
        }

        foreach (var pageId in pageIds)
        {
            if (await permissions.GetLevelAsync(userId, ItemRef.Page(pageId), cancellationToken) < AccessLevel.View)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The zip of a bulk export, if the person asked for it and may still download it.</summary>
    public async Task<(BulkAction Action, Stream Content)?> OpenFileAsync(Guid workspaceId, Guid userId, Guid bulkActionId, CancellationToken cancellationToken)
    {
        var action = await FindAsync(workspaceId, userId, bulkActionId, cancellationToken);
        if (action?.BlobKey is not { } key || !await CanDownloadAsync(action, cancellationToken))
        {
            return null;
        }

        var content = await blobs.OpenReadAsync(key, cancellationToken);
        return content is null ? null : (action, content);
    }

    /// <summary>
    /// Ends a bulk action that is still queued or running, once: it completes or fails, keeps its report for
    /// <see cref="BulkAction.Lifetime"/>, and its <see cref="BulkActionFinished"/> event is saved with the change.
    /// <paramref name="action"/> is updated to match; false when it had finished already.
    /// </summary>
    internal async Task<bool> FinishAsync(BulkAction action, BulkActionStatus status, string? failureReason, string? blobKey, string? fileName)
    {
        var now = Now;
        var expires = now + BulkAction.Lifetime;
        var finished = await db.InTransactionAsync(async ct =>
        {
            var changed = await db.BulkActions
                .Where(a => a.Id == action.Id && (a.Status == BulkActionStatus.Queued || a.Status == BulkActionStatus.Running))
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(a => a.Status, status)
                        .SetProperty(a => a.FailureReason, failureReason)
                        .SetProperty(a => a.BlobKey, blobKey)
                        .SetProperty(a => a.FileName, fileName)
                        .SetProperty(a => a.CompletedUtc, now)
                        .SetProperty(a => a.ExpiresUtc, expires)
                        .SetProperty(a => a.UpdatedUtc, now),
                    ct);
            if (changed == 0)
            {
                return false;
            }

            // The counts are the action's own: only the job that owns it changes them (ADR 0032).
            var counts = await db.BulkActions.AsNoTracking().Where(a => a.Id == action.Id).Select(a => new { a.Done, a.Skipped }).SingleAsync(ct);
            action.Done = counts.Done;
            action.Skipped = counts.Skipped;
            events.Raise(new BulkActionFinished(
                action.Id,
                action.Action.ToString(),
                status.ToString(),
                action.Total.ToString(CultureInfo.InvariantCulture),
                counts.Done.ToString(CultureInfo.InvariantCulture),
                counts.Skipped.ToString(CultureInfo.InvariantCulture),
                AuditParameters(action))
            { WorkspaceId = action.WorkspaceId, ActorUserId = action.RequestedByUserId });
            return true;
        }, CancellationToken.None);
        if (!finished)
        {
            return false;
        }

        action.Status = status;
        action.FailureReason = failureReason;
        action.BlobKey = blobKey;
        action.FileName = fileName;
        action.CompletedUtc = now;
        action.ExpiresUtc = expires;
        action.UpdatedUtc = now;
        logger.LogInformation(
            "Bulk action {BulkActionId} ({Action}) {Status}: {Done} done, {Skipped} skipped of {Total}.",
            action.Id, action.Action, status, action.Done, action.Skipped, action.Total);
        return true;
    }

    /// <summary>Deletes the export files of single guides that a bulk export still holds (they are in its zip, or never will be).</summary>
    internal async Task DeletePartsAsync(Guid bulkActionId, CancellationToken cancellationToken)
    {
        var parts = await db.BulkActionItems.AsNoTracking()
            .Where(i => i.BulkActionId == bulkActionId && i.PartBlobKey != null)
            .Select(i => i.PartBlobKey!)
            .ToListAsync(cancellationToken);
        foreach (var key in parts)
        {
            await blobs.DeleteAsync(key, cancellationToken);
        }

        await db.BulkActionItems.Where(i => i.BulkActionId == bulkActionId && i.PartBlobKey != null)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.PartBlobKey, (string?)null), cancellationToken);
    }

    /// <summary>What the action was given, for the audit log: identifiers, levels and formats, never a name.</summary>
    private static Dictionary<string, string> AuditParameters(BulkAction action)
    {
        var parameters = new Dictionary<string, string>();
        if (action.FolderId is { } folderId)
        {
            parameters["folderId"] = folderId.ToString();
        }

        if (action.TargetUserId is { } targetId)
        {
            parameters["userId"] = targetId.ToString();
        }

        if (action.TargetTeamId is { } teamId)
        {
            parameters["teamId"] = teamId.ToString();
        }

        if (action.Permission is { } permission)
        {
            parameters["permission"] = permission.ToString();
        }

        if (action.Level is { } level)
        {
            parameters["level"] = level.ToString();
        }

        if (action.Format is { } format)
        {
            parameters["format"] = format.ToString();
        }

        return parameters;
    }

    /// <summary>Checks what the action is given and stores it on <paramref name="action"/>; returns the refusal, if any.</summary>
    private async Task<BulkActionRequestResult?> CheckParametersAsync(BulkAction action, BulkActionRequest request, WorkspaceRole role, CancellationToken cancellationToken)
    {
        switch (action.Action)
        {
            case BulkActionKind.Move:
                if (request.FolderId is not { } folderId)
                {
                    return Refused(l["Choose a folder."], "folderId");
                }

                // A folder the person cannot see does not exist for them (ADR 0025).
                var inWorkspace = await db.Folders.AnyAsync(f => f.Id == folderId && f.WorkspaceId == action.WorkspaceId && f.DeletedUtc == null, cancellationToken);
                if (!inWorkspace || await permissions.GetLevelAsync(action.RequestedByUserId, ItemRef.Folder(folderId), cancellationToken) == AccessLevel.None)
                {
                    return Refused(l["The folder was not found."], "folderId");
                }

                if (!await permissions.CanCreateInAsync(action.RequestedByUserId, folderId, cancellationToken))
                {
                    return Refused(l["You cannot move guides into that folder."], "folderId");
                }

                action.FolderId = folderId;
                return null;

            case BulkActionKind.Tag:
                if (Tag.Clean(request.Tag) is not { } name)
                {
                    return Refused(l["A tag has 1 to {0} characters.", Tag.NameMaxLength], "tag");
                }

                var normalized = Tag.Normalize(name);
                if (!WorkspacePermissions.CanRecord(role) && !await db.Tags.AnyAsync(t => t.WorkspaceId == action.WorkspaceId && t.NormalizedName == normalized, cancellationToken))
                {
                    return Refused(l["Only Editors and admins can make new tags."], "tag");
                }

                action.TagName = name;
                return null;

            case BulkActionKind.Share:
                if (request.Permission is not { } permission || !Enum.IsDefined(permission))
                {
                    return Refused(l["Choose View or Edit."], "permission");
                }

                if (request.UserId is not { } shareWith
                    || !await db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == action.WorkspaceId && m.UserId == shareWith, cancellationToken))
                {
                    return Refused(l["That person is not a member of this workspace."], "userId");
                }

                action.TargetUserId = shareWith;
                action.Permission = permission;
                return null;

            case BulkActionKind.Unshare:
                // Not necessarily a member any more: stopping a share is how what they kept is taken back.
                if (request.UserId is not { } unshareWith || unshareWith == Guid.Empty)
                {
                    return Refused(l["Choose a person."], "userId");
                }

                action.TargetUserId = unshareWith;
                return null;

            case BulkActionKind.GiveAccess:
                if (request.Level is not ({ } level and >= AccessLevel.View and <= AccessLevel.Manage))
                {
                    return Refused(l["Choose View, Comment, Edit or Manage."], "level");
                }

                action.Level = level;
                return await CheckPrincipalAsync(action, request, level, cancellationToken);

            case BulkActionKind.RemoveAccess:
                return await CheckPrincipalAsync(action, request, null, cancellationToken);

            case BulkActionKind.Export:
                if (request.Format is not { } format || !Enum.IsDefined(format))
                {
                    return Refused(l["Choose PDF, Word, HTML, Markdown or Nabu guide file."], "format");
                }

                if (format == ExportFormat.Pdf && !exportOptions.Value.PdfEnabled)
                {
                    return Refused(l["PDF export is turned off on this server. Export to Word, HTML or Markdown instead."], "format");
                }

                action.Format = format;
                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// LIB-09: the person or the team whose access is given (at <paramref name="level"/>) or taken away. Giving needs an
    /// active member who can hold the level, or a team of the workspace, so that a mistake is reported at once rather
    /// than for every item. Taking away from a person does not need them to be a member: it is how what a former member
    /// kept is taken back.
    /// </summary>
    private async Task<BulkActionRequestResult?> CheckPrincipalAsync(BulkAction action, BulkActionRequest request, AccessLevel? level, CancellationToken cancellationToken)
    {
        var userId = request.UserId is { } user && user != Guid.Empty ? user : (Guid?)null;
        var teamId = request.TeamId is { } team && team != Guid.Empty ? team : (Guid?)null;
        if (userId is null && teamId is null)
        {
            return Refused(l["Choose a person or a team."], "userId");
        }

        if (userId is not null && teamId is not null)
        {
            return Refused(l["Choose a person or a team, not both."], "teamId");
        }

        if (teamId is { } chosenTeam)
        {
            if (!await db.Teams.AnyAsync(t => t.Id == chosenTeam && t.WorkspaceId == action.WorkspaceId, cancellationToken))
            {
                return Refused(l["That team is not in this workspace."], "teamId");
            }

            action.TargetTeamId = chosenTeam;
            return null;
        }

        if (level is { } given)
        {
            var person = await (from m in db.WorkspaceMembers.AsNoTracking()
                                join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                                where m.WorkspaceId == action.WorkspaceId && m.UserId == userId && m.DeactivatedUtc == null
                                select new { u.DisplayName, m.Role })
                .SingleOrDefaultAsync(cancellationToken);
            if (person is null)
            {
                return Refused(l["That person is not a member of this workspace."], "userId");
            }

            // The same refusals as for one item (GrantService), once for all of them.
            if (person.Role >= WorkspaceRole.Admin)
            {
                return Refused(person.Role == WorkspaceRole.Owner
                    ? l["{0} is a workspace owner and can already manage everything.", person.DisplayName]
                    : l["{0} is a workspace admin and can already manage everything.", person.DisplayName], "userId");
            }

            if (given > PermissionRules.Cap(person.Role))
            {
                return Refused(person.Role == WorkspaceRole.Guest
                    ? l["{0} is a Guest in this workspace, so the most they can be given is “Can comment”.", person.DisplayName]
                    : l["{0} is a Viewer in this workspace, so the most they can be given is “Can comment”.", person.DisplayName], "level");
            }
        }

        action.TargetUserId = userId;
        return null;
    }

    /// <summary>LIB-09: the names of the workspace's folders that the person can still see.</summary>
    private async Task<Dictionary<Guid, string>> VisibleFolderNamesAsync(BulkAction action, IReadOnlyCollection<Guid> folderIds, CancellationToken cancellationToken)
    {
        if (folderIds.Count == 0)
        {
            return [];
        }

        var folders = await db.Folders.AsNoTracking()
            .Where(f => folderIds.Contains(f.Id) && f.WorkspaceId == action.WorkspaceId && f.DeletedUtc == null && f.Kind == FolderKind.Shared)
            .Select(f => new { f.Id, f.Name })
            .ToListAsync(cancellationToken);
        var names = new Dictionary<Guid, string>();
        foreach (var folder in folders)
        {
            if (await permissions.GetLevelAsync(action.RequestedByUserId, ItemRef.Folder(folder.Id), cancellationToken) >= AccessLevel.View)
            {
                names[folder.Id] = folder.Name;
            }
        }

        return names;
    }

    /// <summary>ADR 0074: the titles of the pages the person can still see.</summary>
    private async Task<Dictionary<Guid, string>> VisiblePageTitlesAsync(BulkAction action, IReadOnlyCollection<Guid> pageIds, CancellationToken cancellationToken)
    {
        if (pageIds.Count == 0)
        {
            return [];
        }

        var titles = new Dictionary<Guid, string>();
        foreach (var id in pageIds)
        {
            if (await permissions.FindPageAsync(id, action.RequestedByUserId, cancellationToken) is { } access && access.Page.WorkspaceId == action.WorkspaceId)
            {
                titles[id] = access.Page.Title;
            }
        }

        return titles;
    }

    /// <summary>The titles of the guides the requester can see now, among <paramref name="guideIds"/>.</summary>
    private async Task<Dictionary<Guid, string>> VisibleTitlesAsync(BulkAction action, IReadOnlyCollection<Guid> guideIds, CancellationToken cancellationToken)
    {
        var levels = await permissions.GetGuideLevelsAsync(action.RequestedByUserId, guideIds, cancellationToken);
        var visible = guideIds.Where(id => levels.GetValueOrDefault(id).Level >= AccessLevel.View).ToList();
        if (visible.Count == 0)
        {
            return [];
        }

        var titles = await db.Guides.AsNoTracking()
            .Where(g => visible.Contains(g.Id) && g.WorkspaceId == action.WorkspaceId && g.DeletedUtc == null)
            .Select(g => new { g.Id, g.Title })
            .ToListAsync(cancellationToken);
        return titles.ToDictionary(g => g.Id, g => g.Title);
    }

    private BulkActionRequestResult AlreadyRunning() =>
        new(null, l["You already have a bulk action in progress. Wait for it to finish, then try again."], AlreadyRunning: true);

    private static BulkActionRequestResult Refused(string error, string field) => new(null, error, field);
}
