using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Jobs;

/// <summary>A job that failed for good, as the operator's <c>jobs list</c> shows it.</summary>
public sealed record FailedJob(Guid Id, string Type, int Attempts, string? LastError, DateTime FailedUtc, Guid? WorkspaceId);

/// <summary>How many jobs of a type are waiting (now or later), running, and failed for good.</summary>
public sealed record JobTypeCounts(string Type, int Pending, int Running, int Failed);

public enum FailedWorkSubjectKind
{
    /// <summary>A guide the person looking can see; it can be linked to.</summary>
    Guide,

    /// <summary>A page (PAG-01) the person looking can see; it can be linked to.</summary>
    Page,

    Folder,

    /// <summary>The person whose recording it was (generation makes the guide, so there is none yet).</summary>
    Recorder,
}

/// <summary>What a failed job was for, when it is known and the person looking may see it.</summary>
public sealed record FailedWorkSubject(FailedWorkSubjectKind Kind, Guid Id, string Name);

/// <summary>A failed job of a workspace, as its dashboard shows it: the kind of work in plain words, for what, and when.</summary>
public sealed record FailedWork(Guid JobId, string Type, string Kind, int Attempts, DateTime FailedUtc, FailedWorkSubject? Subject);

/// <summary>The newest failed jobs of a workspace and how many there are in all.</summary>
public sealed record FailedWorkList(IReadOnlyList<FailedWork> Items, int Total);

public enum JobRetryOutcome
{
    Retried,

    /// <summary>No such failed job (in the workspace): it never failed, was tried again already, or is not kept.</summary>
    NotFound,

    /// <summary>The person may not try work of the workspace again.</summary>
    Forbidden,

    /// <summary>The job cannot run again (what it was for is gone); <see cref="JobRetryResult.Reason"/> says why.</summary>
    Refused,
}

public sealed record JobRetryResult(JobRetryOutcome Outcome, string? Reason = null)
{
    public bool Succeeded => Outcome == JobRetryOutcome.Retried;
}

/// <summary>
/// NFR-08: what a type of job needs put back before it is tried again, or why it cannot be. A generation that failed
/// for good marked its recording failed, so the recording goes back to generating; an export goes back to queued.
/// </summary>
public interface IJobRetryPreparation
{
    /// <summary>The <see cref="IJobPayload.JobType"/> it prepares.</summary>
    string JobType { get; }

    /// <summary>
    /// Puts back what the job needs, in the caller's transaction. Returns null when the job can run again, otherwise why
    /// it cannot, in words for the person who asked.
    /// </summary>
    Task<string?> PrepareAsync(string payloadJson, CancellationToken cancellationToken);
}

/// <summary>
/// NFR-08: background work that failed for good (<see cref="JobStatus.Failed"/>). The server's operator lists it and
/// tries it again from the command line (<c>jobs list</c>, <c>jobs retry</c>); the Owners and Admins of a workspace see
/// the work of their workspace (<see cref="Job.WorkspaceId"/>) on its dashboard, and try it again there. Trying again
/// puts the job back in the queue with its attempts reset, so a worker runs it in a moment, and is audited
/// (<c>job.retried</c>).
/// </summary>
public sealed partial class FailedJobService(
    NabuDbContext db,
    IDomainEvents events,
    IPermissionService permissions,
    IEnumerable<IJobRetryPreparation> preparations,
    JobSignal signal,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<FailedJobService> logger)
{
    /// <summary>How far back a workspace's dashboard looks; older failures are left to the operator.</summary>
    public static readonly TimeSpan DashboardPeriod = TimeSpan.FromDays(30);

    /// <summary>How many failed jobs a workspace's dashboard lists.</summary>
    public const int DashboardLimit = 10;

    /// <summary>Every job that failed for good, newest first.</summary>
    public async Task<IReadOnlyList<FailedJob>> ListAsync(CancellationToken cancellationToken) =>
        await db.Jobs.AsNoTracking()
            .Where(j => j.Status == JobStatus.Failed)
            .OrderByDescending(j => j.CompletedUtc)
            .Select(j => new FailedJob(j.Id, j.Type, j.Attempts, j.LastError, j.CompletedUtc ?? j.CreatedUtc, j.WorkspaceId))
            .ToListAsync(cancellationToken);

    /// <summary>The jobs that are not done, by type: waiting, running and failed for good.</summary>
    public async Task<IReadOnlyList<JobTypeCounts>> CountAsync(CancellationToken cancellationToken)
    {
        var rows = await db.Jobs.AsNoTracking()
            .Where(j => j.Status != JobStatus.Succeeded)
            .GroupBy(j => new { j.Type, j.Status })
            .Select(g => new { g.Key.Type, g.Key.Status, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return [.. rows.GroupBy(r => r.Type)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new JobTypeCounts(
                g.Key,
                g.Where(r => r.Status == JobStatus.Pending).Sum(r => r.Count),
                g.Where(r => r.Status == JobStatus.Running).Sum(r => r.Count),
                g.Where(r => r.Status == JobStatus.Failed).Sum(r => r.Count)))];
    }

    /// <summary>
    /// The work of a workspace that failed for good in the last <see cref="DashboardPeriod"/>, newest first, for its
    /// dashboard. What each job was for is named only when <paramref name="viewerId"/> may see it.
    /// </summary>
    public async Task<FailedWorkList> ListForWorkspaceAsync(Guid workspaceId, Guid viewerId, CancellationToken cancellationToken)
    {
        var since = time.GetUtcNow().UtcDateTime - DashboardPeriod;
        var failed = db.Jobs.AsNoTracking().Where(j => j.WorkspaceId == workspaceId && j.Status == JobStatus.Failed && j.CompletedUtc >= since);
        var total = await failed.CountAsync(cancellationToken);
        if (total == 0)
        {
            return new FailedWorkList([], 0);
        }

        var jobs = await failed
            .OrderByDescending(j => j.CompletedUtc)
            .Take(DashboardLimit)
            .Select(j => new { j.Id, j.Type, j.Attempts, j.CompletedUtc, j.PayloadJson, j.PayloadProtected })
            .ToListAsync(cancellationToken);
        var named = jobs.Select(j => (j.Id, Ids: j.PayloadProtected ? default : PayloadIds.Of(j.PayloadJson))).ToList();
        var subjects = await SubjectsAsync(workspaceId, viewerId, named, cancellationToken);
        return new FailedWorkList(
            [.. jobs.Select(j => new FailedWork(j.Id, j.Type, Describe(j.Type), j.Attempts, j.CompletedUtc!.Value, subjects.GetValueOrDefault(j.Id)))],
            total);
    }

    /// <summary>The kind of work a job type does, in plain words in the current language.</summary>
    public string Describe(string jobType) => jobType switch
    {
        "recording.generate" => l["Making a guide from a recording"],
        "guide.render-images" => l["Preparing the screenshots of a guide"],
        "page.render-images" => l["Preparing the images of a page"],
        "guide.export" => l["Exporting a guide or page"],
        "guide.automatic-version" => l["Keeping a version of a guide or page"],
        "guide.publish-existing" => l["Publishing the guides of a folder that now needs approval"],
        "redaction.schedule-review" => l["Starting the review of blurred screenshots"],
        "outbox.dispatch" => l["Passing an event on to the audit log, notifications and webhooks"],
        "webhook.deliver" => l["Sending a webhook"],
        _ => l["Other background work"],
    };

    /// <summary>The operator's <c>jobs retry</c>: any job that failed for good, with no actor.</summary>
    public Task<JobRetryResult> RetryAsync(Guid jobId, CancellationToken cancellationToken) =>
        RetryCoreAsync(jobId, null, null, cancellationToken);

    /// <summary>
    /// Try again on a workspace's dashboard: a failed job of that workspace only, and only by one of its Owners or Admins
    /// (checked here against their membership, whatever the caller checked).
    /// </summary>
    public async Task<JobRetryResult> RetryInWorkspaceAsync(Guid workspaceId, Guid actorUserId, Guid jobId, CancellationToken cancellationToken)
    {
        var role = await db.WorkspaceMembers.AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId && m.UserId == actorUserId)
            .Select(m => (WorkspaceRole?)m.Role)
            .SingleOrDefaultAsync(cancellationToken);
        if (role is not { } current || !WorkspacePermissions.CanManageSettings(current))
        {
            return new JobRetryResult(JobRetryOutcome.Forbidden, l["Only the workspace's Owners and Admins can try failed work again."]);
        }

        return await RetryCoreAsync(jobId, workspaceId, actorUserId, cancellationToken);
    }

    private async Task<JobRetryResult> RetryCoreAsync(Guid jobId, Guid? workspaceId, Guid? actorUserId, CancellationToken cancellationToken)
    {
        var job = await db.Jobs.AsNoTracking()
            .Where(j => j.Id == jobId && j.Status == JobStatus.Failed && (workspaceId == null || j.WorkspaceId == workspaceId))
            .Select(j => new { j.Type, j.PayloadJson, j.PayloadProtected, j.WorkspaceId })
            .SingleOrDefaultAsync(cancellationToken);
        if (job is null)
        {
            return NotFound();
        }

        var preparation = job.PayloadProtected ? null : preparations.FirstOrDefault(p => string.Equals(p.JobType, job.Type, StringComparison.Ordinal));
        var result = await db.InTransactionAsync(
            async ct =>
            {
                if (preparation is not null && await preparation.PrepareAsync(job.PayloadJson, ct) is { } refusal)
                {
                    return new JobRetryResult(JobRetryOutcome.Refused, refusal);
                }

                // Only a job that is still failed: two people trying again at once put it back once.
                var now = time.GetUtcNow().UtcDateTime;
                var reset = await db.Jobs
                    .Where(j => j.Id == jobId && j.Status == JobStatus.Failed)
                    .ExecuteUpdateAsync(
                        set => set
                            .SetProperty(j => j.Status, JobStatus.Pending)
                            .SetProperty(j => j.Attempts, 0)
                            .SetProperty(j => j.RunAfterUtc, now)
                            .SetProperty(j => j.CompletedUtc, (DateTime?)null)
                            .SetProperty(j => j.LockedUntilUtc, (DateTime?)null)
                            .SetProperty(j => j.LockedBy, (string?)null),
                        ct);
                if (reset == 0)
                {
                    return NotFound();
                }

                events.Raise(new JobRetried(jobId, job.Type) { WorkspaceId = job.WorkspaceId, ActorUserId = actorUserId });
                return new JobRetryResult(JobRetryOutcome.Retried);
            },
            cancellationToken);
        if (result.Succeeded)
        {
            if (actorUserId is { } actor)
            {
                LogRetried(jobId, job.Type, actor);
            }
            else
            {
                LogRetriedByOperator(jobId, job.Type);
            }

            signal.Notify();
        }

        return result;
    }

    private JobRetryResult NotFound() =>
        new(JobRetryOutcome.NotFound, l["That work is not waiting to be tried again: it was tried again already, or is no longer kept."]);

    /// <summary>What each job was for: a guide, page or folder the viewer can see, or whose recording it was.</summary>
    private async Task<Dictionary<Guid, FailedWorkSubject>> SubjectsAsync(
        Guid workspaceId, Guid viewerId, List<(Guid JobId, PayloadIds Ids)> jobs, CancellationToken cancellationToken)
    {
        // Only rows of this workspace, whatever a payload names.
        var exportIds = jobs.Select(j => j.Ids.ExportId).OfType<Guid>().ToList();
        var exports = await db.ExportFiles.AsNoTracking()
            .Where(e => exportIds.Contains(e.Id)
                && (db.Guides.Any(g => g.Id == e.GuideId && g.WorkspaceId == workspaceId) || db.Pages.Any(p => p.Id == e.PageId && p.WorkspaceId == workspaceId)))
            .Select(e => new { e.Id, e.GuideId, e.PageId })
            .ToDictionaryAsync(e => e.Id, cancellationToken);
        var recordingIds = jobs.Select(j => j.Ids.RecordingId).OfType<Guid>().ToList();
        var recordings = await (from r in db.Recordings.AsNoTracking()
                                join u in db.Users.AsNoTracking() on r.UserId equals u.Id
                                where recordingIds.Contains(r.Id) && r.WorkspaceId == workspaceId
                                select new { r.Id, r.GuideId, r.UserId, u.DisplayName }).ToDictionaryAsync(r => r.Id, cancellationToken);

        Guid? GuideOf(PayloadIds ids) =>
            ids.GuideId
            ?? (ids.ExportId is { } export && exports.TryGetValue(export, out var exported) ? exported.GuideId : null)
            ?? (ids.RecordingId is { } recording && recordings.TryGetValue(recording, out var recorded) ? recorded.GuideId : null);

        Guid? PageOf(PayloadIds ids) =>
            ids.PageId ?? (ids.ExportId is { } export && exports.TryGetValue(export, out var exported) ? exported.PageId : null);

        var guideIds = jobs.Select(j => GuideOf(j.Ids)).OfType<Guid>().Distinct().ToList();
        var levels = await permissions.GetGuideLevelsAsync(viewerId, guideIds, cancellationToken);
        var visibleGuides = guideIds.Where(id => levels.GetValueOrDefault(id).Level >= AccessLevel.View).ToList();
        var guides = await db.Guides.AsNoTracking()
            .Where(g => visibleGuides.Contains(g.Id) && g.WorkspaceId == workspaceId)
            .ToDictionaryAsync(g => g.Id, g => g.Title, cancellationToken);

        var visiblePages = new List<Guid>();
        foreach (var pageId in jobs.Select(j => PageOf(j.Ids)).OfType<Guid>().Distinct())
        {
            if (await permissions.GetLevelAsync(viewerId, ItemRef.Page(pageId), cancellationToken) >= AccessLevel.View)
            {
                visiblePages.Add(pageId);
            }
        }

        var pages = await db.Pages.AsNoTracking()
            .Where(p => visiblePages.Contains(p.Id) && p.WorkspaceId == workspaceId)
            .ToDictionaryAsync(p => p.Id, p => p.Title, cancellationToken);

        var folderIds = jobs.Select(j => j.Ids.FolderId).OfType<Guid>().Distinct().ToList();
        var folderLevels = await permissions.GetFolderLevelsAsync(viewerId, folderIds, cancellationToken);
        var visibleFolders = folderIds.Where(id => folderLevels.GetValueOrDefault(id) >= AccessLevel.View).ToList();
        var folders = await db.Folders.AsNoTracking()
            .Where(f => visibleFolders.Contains(f.Id) && f.WorkspaceId == workspaceId)
            .ToDictionaryAsync(f => f.Id, f => f.Name, cancellationToken);

        var subjects = new Dictionary<Guid, FailedWorkSubject>();
        foreach (var (jobId, ids) in jobs)
        {
            if (GuideOf(ids) is { } guideId && guides.TryGetValue(guideId, out var title))
            {
                subjects[jobId] = new FailedWorkSubject(FailedWorkSubjectKind.Guide, guideId, title);
            }
            else if (PageOf(ids) is { } pageId && pages.TryGetValue(pageId, out var pageTitle))
            {
                subjects[jobId] = new FailedWorkSubject(FailedWorkSubjectKind.Page, pageId, pageTitle);
            }
            else if (ids.FolderId is { } folderId && folders.TryGetValue(folderId, out var name))
            {
                subjects[jobId] = new FailedWorkSubject(FailedWorkSubjectKind.Folder, folderId, name);
            }
            else if (ids.RecordingId is { } recordingId && recordings.TryGetValue(recordingId, out var recording))
            {
                subjects[jobId] = new FailedWorkSubject(FailedWorkSubjectKind.Recorder, recording.UserId, recording.DisplayName);
            }
        }

        return subjects;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed job {JobId} ({JobType}) was put back in the queue by user {ActorUserId}.")]
    private partial void LogRetried(Guid jobId, string jobType, Guid actorUserId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed job {JobId} ({JobType}) was put back in the queue by the operator.")]
    private partial void LogRetriedByOperator(Guid jobId, string jobType);

    /// <summary>
    /// The IDs a payload names that say what the job was for. An automatic version names a page as its
    /// <c>guideId</c> with the type <see cref="ItemType.Page"/>.
    /// </summary>
    private readonly record struct PayloadIds(Guid? GuideId, Guid? PageId, Guid? ExportId, Guid? RecordingId, Guid? FolderId)
    {
        public static PayloadIds Of(string json)
        {
            var named = JobPayloads.IdIn(json, "guideId");
            var isPage = JobPayloads.ItemTypeIn(json) == ItemType.Page;
            return new(
                isPage ? null : named,
                isPage ? named : JobPayloads.IdIn(json, "pageId"),
                JobPayloads.IdIn(json, "exportId"),
                JobPayloads.IdIn(json, "recordingId"),
                JobPayloads.IdIn(json, "folderId"));
        }
    }
}
