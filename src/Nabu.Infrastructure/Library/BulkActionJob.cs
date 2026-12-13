using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Library;

/// <summary>
/// LIB-09 (ADR 0032): one run over a bulk action, from the cursor <paramref name="From"/>. A run does a batch of guides,
/// then queues the next run with the new cursor, so the work survives restarts and no run outlives its lease.
/// </summary>
/// <param name="From">
/// The cursor the run was queued with. Only the run whose cursor is the action's <see cref="BulkAction.BatchStart"/>
/// works on it: a run repeated after a crash, once its successor is queued, does nothing.
/// </param>
public sealed record BulkActionJob(Guid BulkActionId, int From) : IJobPayload
{
    public static string JobType => "library.bulk-action";

    /// <summary>Per run. A guide that fails is skipped rather than retried, so these are for the database or storage failing.</summary>
    public static int MaxAttempts => 5;
}

/// <summary>
/// Works through a bulk action a guide at a time, each in a scope of its own, with the same commands as the single
/// actions (<see cref="FolderCommands"/>, <see cref="TagService"/>, <see cref="TrashService"/>,
/// <see cref="SharingService"/>, <see cref="GrantService"/>, <see cref="ExportGuideJobHandler.WriteFileAsync"/>). Each guide's permission is checked when its turn
/// comes; a guide the person cannot see then is "not found". Each guide's outcome is saved with the cursor, so a run
/// that stops part-way resumes after the last guide it finished. The commands' refusals are written in the requester's
/// language (L10N-01). A bulk export stores each guide's export, then packs them into one zip in a run of its own.
/// </summary>
internal sealed class BulkActionJobHandler(
    NabuDbContext db,
    BulkActionService bulk,
    IServiceScopeFactory scopes,
    IJobQueue jobs,
    IDomainEvents events,
    IBlobStore blobs,
    IBulkActionNotifier notifier,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<BulkActionJobHandler> logger) : IJobHandler<BulkActionJob>
{
    /// <summary>The most guides one run does before it hands over to the next.</summary>
    public const int BatchSize = 50;

    /// <summary>How long one run works before it hands over to the next, well within the job's lease.</summary>
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether progress is pushed after the guide at <paramref name="position"/>: in steps of about 1% and after the
    /// last guide, so a page gets at most about 100 messages however many guides there are.
    /// </summary>
    internal static bool IsProgressStep(int position, int total) =>
        position == total || position % ((total + 99) / 100) == 0;

    public async Task HandleAsync(BulkActionJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(context);
        var action = await db.BulkActions.AsNoTracking().SingleOrDefaultAsync(a => a.Id == payload.BulkActionId, cancellationToken);
        if (action is null || action.IsFinished || action.BatchStart != payload.From)
        {
            // Gone, finished, or a run whose successor is already queued.
            return;
        }

        var culture = await db.Users.Where(u => u.Id == action.RequestedByUserId).Select(u => u.Culture).SingleOrDefaultAsync(cancellationToken);
        try
        {
            if (action.Status == BulkActionStatus.Queued)
            {
                await StartAsync(action, cancellationToken);
            }

            var started = time.GetTimestamp();
            var processed = 0;
            while (action.Position < action.Total && (processed == 0 || (processed < BatchSize && time.GetElapsedTime(started) < TimeBudget)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = await db.BulkActionItems.AsNoTracking()
                    .SingleAsync(i => i.BulkActionId == action.Id && i.Position == action.Position, cancellationToken);
                var result = await ProcessAsync(action, item, culture, cancellationToken);
                await RecordAsync(action, item, result);
                processed++;
                if (IsProgressStep(action.Position, action.Total))
                {
                    await notifier.BulkActionChangedAsync(action, cancellationToken);
                }
            }

            // More guides to do, or the zip to make: the next run takes over from the cursor, with a lease of its own.
            if (action.Position < action.Total || (action.Action == BulkActionKind.Export && processed > 0))
            {
                await ContinueAsync(action);
                return;
            }

            var (blobKey, fileName) = action.Action == BulkActionKind.Export ? await PackAsync(action, culture, cancellationToken) : (null, null);
            if (await bulk.FinishAsync(action, BulkActionStatus.Completed, null, blobKey, fileName))
            {
                await notifier.BulkActionChangedAsync(action, cancellationToken);
            }

            if (action.Action == BulkActionKind.Export)
            {
                await DeletePartsAsync(action);
            }
        }
        catch (ExportUnavailableException ex)
        {
            // The server cannot make the format (Chromium is missing): no guide would fare better.
            await FailAsync(action, ex.Message);
        }
        catch (Exception ex) when (context.Attempt >= BulkActionJob.MaxAttempts && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Bulk action {BulkActionId} failed on its last attempt.", action.Id);
            await FailAsync(action, BulkActionService.GenericFailure);
            throw;
        }
    }

    private async Task StartAsync(BulkAction action, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await db.BulkActions.Where(a => a.Id == action.Id && a.Status == BulkActionStatus.Queued)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(a => a.Status, BulkActionStatus.Running)
                    .SetProperty(a => a.StartedUtc, now)
                    .SetProperty(a => a.UpdatedUtc, now),
                cancellationToken);
        action.Status = BulkActionStatus.Running;
        action.StartedUtc = now;
        action.UpdatedUtc = now;
        await notifier.BulkActionChangedAsync(action, cancellationToken);
    }

    /// <summary>
    /// Does the action to one guide, in a scope of its own (its own context and permission answers), as the person who
    /// asked for it. An unexpected error skips the guide, so one guide cannot hold up the others.
    /// </summary>
    private async Task<ItemResult> ProcessAsync(BulkAction action, BulkActionItem item, string? culture, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            if (action.Action is BulkActionKind.GiveAccess or BulkActionKind.RemoveAccess)
            {
                return await ProcessAccessAsync(action, item, culture, services, cancellationToken);
            }

            if (item.ItemType == ItemType.Page)
            {
                return await ProcessPageAsync(action, item, culture, services, cancellationToken);
            }

            // Checked now, when the guide's turn comes, never when the action was asked for.
            var access = await services.GetRequiredService<IPermissionService>().FindGuideAsync(item.GuideId, action.RequestedByUserId, cancellationToken);
            if (access is null || access.Guide.WorkspaceId != action.WorkspaceId)
            {
                return action.Action == BulkActionKind.Delete && await DeletedByRequesterAsync(action, item.GuideId, cancellationToken)
                    ? ItemResult.Done
                    : ItemResult.NotFound;
            }

            using (CultureScope.For(culture))
            {
                return action.Action switch
                {
                    BulkActionKind.Move => Moved(await services.GetRequiredService<FolderCommands>().MoveGuideAsync(access, action.FolderId!.Value, cancellationToken)),
                    BulkActionKind.Tag => ItemResult.From(await services.GetRequiredService<TagService>().AddTagAsync(access, action.TagName!, cancellationToken)),
                    BulkActionKind.Delete => ItemResult.From(await services.GetRequiredService<TrashService>().DeleteGuideAsync(access, cancellationToken)),
                    BulkActionKind.Share => ItemResult.From(await services.GetRequiredService<SharingService>().ShareAsync(access, action.TargetUserId!.Value, action.Permission!.Value, cancellationToken)),
                    BulkActionKind.Unshare => ItemResult.From(await services.GetRequiredService<SharingService>().UnshareAsync(access, action.TargetUserId!.Value, cancellationToken)),
                    BulkActionKind.Export => await ExportAsync(action, item, access, services.GetRequiredService<ExportGuideJobHandler>(), cancellationToken),
                    _ => throw new InvalidOperationException($"Bulk action {action.Id} has an unknown action {action.Action}."),
                };
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not ExportUnavailableException)
        {
            logger.LogError(ex, "Bulk action {BulkActionId} could not process guide {GuideId}; the guide is skipped.", action.Id, item.GuideId);
            using (CultureScope.For(culture))
            {
                return ItemResult.Skipped(l["Something went wrong with this guide. Try again."]);
            }
        }
    }

    /// <summary>
    /// ADR 0074: does the action to one page, with the same commands as for a single page, which check the person's
    /// permission on it now. A bulk export holds pages too, in the formats pages are exported in (PDF, Word and HTML).
    /// </summary>
    private async Task<ItemResult> ProcessPageAsync(BulkAction action, BulkActionItem item, string? culture, IServiceProvider services, CancellationToken cancellationToken)
    {
        var access = await services.GetRequiredService<IPermissionService>().FindPageAsync(item.GuideId, action.RequestedByUserId, cancellationToken);
        if (access is null || access.Page.WorkspaceId != action.WorkspaceId)
        {
            return action.Action == BulkActionKind.Delete && await DeletedByRequesterAsync(action, item.GuideId, cancellationToken, ItemType.Page)
                ? ItemResult.Done
                : ItemResult.NotFound;
        }

        using (CultureScope.For(culture))
        {
            var grants = services.GetRequiredService<GrantService>();
            return action.Action switch
            {
                BulkActionKind.Move => Moved(await services.GetRequiredService<FolderCommands>().MoveItemAsync(access, action.FolderId!.Value, cancellationToken)),
                BulkActionKind.Tag => ItemResult.From(await services.GetRequiredService<TagService>().AddTagAsync(access, action.TagName!, cancellationToken)),
                BulkActionKind.Delete => ItemResult.From(await services.GetRequiredService<TrashService>().DeletePageAsync(access, cancellationToken)),
                BulkActionKind.Share => Granted(await grants.SetAsync(access.UserId, access.Item, PrincipalType.User, action.TargetUserId!.Value, action.Permission == SharePermission.Edit ? AccessLevel.Edit : AccessLevel.View, cancellationToken)),
                BulkActionKind.Unshare => Granted(await grants.RemoveAsync(access.UserId, access.Item, PrincipalType.User, action.TargetUserId!.Value, cancellationToken)),
                BulkActionKind.Export when ExportService.PagesExportAs(action.Format!.Value) =>
                    await ExportAsync(action, item, access, services.GetRequiredService<ExportGuideJobHandler>(), cancellationToken),
                BulkActionKind.Export => ItemResult.Skipped(l["Pages are not exported as Nabu guide files: this export leaves them out."]),
                _ => throw new InvalidOperationException($"Bulk action {action.Id} has an unknown action {action.Action}."),
            };
        }
    }

    /// <summary>
    /// LIB-09: gives the person or the team the action's level on one guide, page or folder, or takes away what they
    /// were given there, with the same command as the access dialog (<see cref="GrantService"/>): it needs Manage on the
    /// item now, and treats an item the requester cannot see as not found. An item of another workspace is not found
    /// either.
    /// </summary>
    private static async Task<ItemResult> ProcessAccessAsync(BulkAction action, BulkActionItem item, string? culture, IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<NabuDbContext>();
        var id = item.GuideId;
        var (target, inWorkspace) = item.ItemType switch
        {
            ItemType.Page => (ItemRef.Page(id), await db.Pages.AnyAsync(p => p.Id == id && p.WorkspaceId == action.WorkspaceId, cancellationToken)),
            ItemType.Folder => (ItemRef.Folder(id), await db.Folders.AnyAsync(f => f.Id == id && f.WorkspaceId == action.WorkspaceId, cancellationToken)),
            _ => (ItemRef.Guide(id), await db.Guides.AnyAsync(g => g.Id == id && g.WorkspaceId == action.WorkspaceId, cancellationToken)),
        };
        if (!inWorkspace)
        {
            return ItemResult.NotFound;
        }

        var (principalType, principalId) = action.TargetTeamId is { } team ? (PrincipalType.Team, team) : (PrincipalType.User, action.TargetUserId!.Value);
        var grants = services.GetRequiredService<GrantService>();
        using (CultureScope.For(culture))
        {
            return Granted(action.Action == BulkActionKind.GiveAccess
                ? await grants.SetAsync(action.RequestedByUserId, target, principalType, principalId, action.Level!.Value, cancellationToken)
                : await grants.RemoveAsync(action.RequestedByUserId, target, principalType, principalId, cancellationToken));
        }
    }

    private static ItemResult Granted(AccessResult result) => result.Outcome switch
    {
        LibraryOutcome.Done => ItemResult.Done,
        LibraryOutcome.NotFound => ItemResult.NotFound,
        _ => ItemResult.Skipped(result.Error),
    };

    private ItemResult Moved(FolderResult result) => result.Outcome switch
    {
        LibraryOutcome.Done => ItemResult.Done,
        LibraryOutcome.NotFound => ItemResult.Skipped(l["The folder was not found."]),
        _ => ItemResult.Skipped(result.Error),
    };

    /// <summary>
    /// Writes the guide's (or, ADR 0074, the page's) export and stores it as a part of the bulk export; ADM-04 audits it
    /// as a single export.
    /// </summary>
    private async Task<ItemResult> ExportAsync(BulkAction action, BulkActionItem item, IItemAccess access, ExportGuideJobHandler exports, CancellationToken cancellationToken)
    {
        var format = action.Format!.Value;
        var work = Directory.CreateTempSubdirectory("nabu-bulk-");
        try
        {
            var file = Path.Combine(work.FullName, "export.out");
            var document = access is PageAccess page
                ? await exports.WritePageFileAsync(page.Page, format, action.RequestedByUserId, work.FullName, file, ExportProgress.None, cancellationToken)
                : await exports.WriteFileAsync(((GuideAccess)access).Guide, format, action.RequestedByUserId, work.FullName, file, ExportProgress.None, cancellationToken);
            var key = BulkExportFiles.PartKey(action.Id, item.Position, format);
            await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                await blobs.PutAsync(key, input, cancellationToken);
            }

            var name = ExportFileNames.BaseName(document.Title);
            return new ItemResult(
                BulkItemOutcome.Done,
                PartBlobKey: key,
                PartName: name.Length > BulkActionItem.PartNameMaxLength ? name[..BulkActionItem.PartNameMaxLength] : name,
                EmbeddedGuideIds: ExportFile.JoinGuideIds(document.EmbeddedGuides),
                Event: access is PageAccess
                    ? new ExportRequested(null, access.Title, action.Id, format.ToString(), access.Item.Id) { WorkspaceId = action.WorkspaceId, ActorUserId = action.RequestedByUserId }
                    : new ExportRequested(access.Item.Id, access.Title, action.Id, format.ToString()) { WorkspaceId = action.WorkspaceId, ActorUserId = action.RequestedByUserId });
        }
        finally
        {
            DeleteFolder(work);
        }
    }

    /// <summary>
    /// After a stop between deleting a guide and saving that it was done, the guide is in the trash and so "not found":
    /// it counts as done if the requester deleted it since the action started.
    /// </summary>
    private Task<bool> DeletedByRequesterAsync(BulkAction action, Guid itemId, CancellationToken cancellationToken, ItemType type = ItemType.Guide) =>
        db.TrashEntries.AsNoTracking().AnyAsync(
            e => e.ItemType == type && e.ItemId == itemId && e.DeletedByUserId == action.RequestedByUserId && e.DeletedUtc >= action.StartedUtc,
            cancellationToken);

    /// <summary>
    /// Saves a guide's outcome and moves the cursor past it in one transaction, even when the job is being stopped: the
    /// command has been done, so it must not be done again.
    /// </summary>
    private async Task RecordAsync(BulkAction action, BulkActionItem item, ItemResult result)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var done = result.Outcome == BulkItemOutcome.Done ? 1 : 0;
        var reason = result.Reason is { Length: > BulkActionItem.ReasonMaxLength } longReason ? longReason[..BulkActionItem.ReasonMaxLength] : result.Reason;
        await db.InTransactionAsync(async ct =>
        {
            await db.BulkActionItems.Where(i => i.BulkActionId == action.Id && i.Position == item.Position)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(i => i.Outcome, result.Outcome)
                        .SetProperty(i => i.Reason, reason)
                        .SetProperty(i => i.PartBlobKey, result.PartBlobKey)
                        .SetProperty(i => i.PartName, result.PartName)
                        .SetProperty(i => i.EmbeddedGuideIds, result.EmbeddedGuideIds),
                    ct);
            await db.BulkActions.Where(a => a.Id == action.Id && a.Position == item.Position)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(a => a.Position, item.Position + 1)
                        .SetProperty(a => a.Done, a => a.Done + done)
                        .SetProperty(a => a.Skipped, a => a.Skipped + 1 - done)
                        .SetProperty(a => a.UpdatedUtc, now),
                    ct);
            if (result.Event is { } domainEvent)
            {
                events.Raise(domainEvent);
            }

            return 0;
        }, CancellationToken.None);

        // The staged events are written: nothing tracked is needed any more.
        db.ChangeTracker.Clear();
        action.Position = item.Position + 1;
        action.Done += done;
        action.Skipped += 1 - done;
        action.UpdatedUtc = now;
    }

    /// <summary>Hands over to the next run, queued with the cursor; from now on only that run may work on the action.</summary>
    private async Task ContinueAsync(BulkAction action)
    {
        var from = action.Position;
        await db.InTransactionAsync(async ct =>
        {
            var moved = await db.BulkActions.Where(a => a.Id == action.Id && a.BatchStart == action.BatchStart)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.BatchStart, from), ct);
            if (moved == 1)
            {
                jobs.Enqueue(new BulkActionJob(action.Id, from));
            }

            return moved;
        }, CancellationToken.None);
        db.ChangeTracker.Clear();
        action.BatchStart = from;
    }

    /// <summary>
    /// Packs every exported guide into one zip, in the order asked for. A guide whose part has gone missing is counted as
    /// skipped rather than left out silently. Returns the zip's key and name, or nothing when no guide was exported.
    /// </summary>
    private async Task<(string? BlobKey, string? FileName)> PackAsync(BulkAction action, string? culture, CancellationToken cancellationToken)
    {
        var parts = await db.BulkActionItems.AsNoTracking()
            .Where(i => i.BulkActionId == action.Id && i.Outcome == BulkItemOutcome.Done && i.PartBlobKey != null)
            .OrderBy(i => i.Position)
            .ToListAsync(cancellationToken);
        if (parts.Count == 0)
        {
            return (null, null);
        }

        var work = Directory.CreateTempSubdirectory("nabu-bulk-zip-");
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            var file = Path.Combine(work.FullName, "guides.zip");
            var missing = new List<BulkActionItem>();
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);
                var writer = new BulkExportZip(zip, action.Format!.Value, work.FullName, now);
                foreach (var part in parts)
                {
                    await using var content = await blobs.OpenReadAsync(part.PartBlobKey!, cancellationToken);
                    if (content is null)
                    {
                        logger.LogWarning("The export of guide {GuideId} for bulk action {BulkActionId} is missing; the guide is counted as skipped.", part.GuideId, action.Id);
                        missing.Add(part);
                        continue;
                    }

                    await writer.AddAsync(part.PartName ?? ExportFileNames.BaseName(null), content, cancellationToken);
                }
            }

            if (missing.Count == parts.Count)
            {
                await SkipMissingAsync(action, missing, culture);
                return (null, null);
            }

            var key = BulkExportFiles.ZipKey(action.Id);
            await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                await blobs.PutAsync(key, input, cancellationToken);
            }

            await SkipMissingAsync(action, missing, culture);
            string fileName;
            using (CultureScope.For(culture))
            {
                fileName = BulkExportFiles.FileName(action.Format!.Value, now, l);
            }

            logger.LogInformation("Bulk export {BulkActionId}: {Guides} guides packed ({Bytes} bytes).", action.Id, parts.Count - missing.Count, new FileInfo(file).Length);
            return (key, fileName);
        }
        finally
        {
            DeleteFolder(work);
        }
    }

    private async Task SkipMissingAsync(BulkAction action, List<BulkActionItem> missing, string? culture)
    {
        if (missing.Count == 0)
        {
            return;
        }

        string reason;
        using (CultureScope.For(culture))
        {
            reason = l["This guide could not be added to the zip. Export it again."];
        }

        var positions = missing.Select(i => i.Position).ToList();
        await db.InTransactionAsync(async ct =>
        {
            await db.BulkActionItems.Where(i => i.BulkActionId == action.Id && positions.Contains(i.Position))
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.Outcome, BulkItemOutcome.Skipped).SetProperty(i => i.Reason, reason), ct);
            await db.BulkActions.Where(a => a.Id == action.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.Done, a => a.Done - positions.Count).SetProperty(a => a.Skipped, a => a.Skipped + positions.Count), ct);
            return 0;
        }, CancellationToken.None);
        action.Done -= positions.Count;
        action.Skipped += positions.Count;
    }

    /// <summary>Records the failure even if the job is being stopped, so the person is not left waiting.</summary>
    private async Task FailAsync(BulkAction action, string reason)
    {
        if (await bulk.FinishAsync(action, BulkActionStatus.Failed, reason, null, null))
        {
            await notifier.BulkActionChangedAsync(action, CancellationToken.None);
        }

        if (action.Action == BulkActionKind.Export)
        {
            await DeletePartsAsync(action);
        }
    }

    /// <summary>The parts are in the zip now, or will never be: they go. Any left behind go when the action expires.</summary>
    private async Task DeletePartsAsync(BulkAction action)
    {
        try
        {
            await bulk.DeletePartsAsync(action.Id, CancellationToken.None);
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "The guide exports of bulk action {BulkActionId} could not all be deleted; the clean-up deletes them later.", action.Id);
        }
    }

    private void DeleteFolder(DirectoryInfo folder)
    {
        try
        {
            folder.Delete(recursive: true);
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "The temporary folder {Folder} could not be deleted.", folder.FullName);
        }
    }

    /// <summary>What happened to one guide: done, or skipped with a reason (null: not found), and for an export its part.</summary>
    private sealed record ItemResult(BulkItemOutcome Outcome, string? Reason = null, string? PartBlobKey = null, string? PartName = null, DomainEvent? Event = null, string? EmbeddedGuideIds = null)
    {
        public static ItemResult Done { get; } = new(BulkItemOutcome.Done);

        public static ItemResult NotFound { get; } = new(BulkItemOutcome.Skipped);

        public static ItemResult Skipped(string? reason) => new(BulkItemOutcome.Skipped, reason);

        public static ItemResult From(Core.Common.OperationResult result) => result.Succeeded ? Done : Skipped(result.Error);

        public static ItemResult From<T>(Core.Common.OperationResult<T> result) => result.Succeeded ? Done : Skipped(result.Error);
    }
}
