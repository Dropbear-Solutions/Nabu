using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>ADM-01: someone who owns guides, and how many.</summary>
public sealed record DashboardOwner(Guid UserId, string DisplayName, int Guides);

/// <summary>ADM-01: how many of something there were on a day (UTC).</summary>
public sealed record DailyCount(DateOnly Day, int Count);

/// <summary>
/// ADM-01 (ADR 0044): a workspace at a glance, for its Owners and Admins: who is in it, what it holds and how much
/// space its screenshots take. Guides and steps in the trash are counted apart; screenshots are counted once however
/// many steps (or copies) show them, as they are stored once (ADR 0027). ADM-01 (ADR 0075): its pages, the images,
/// videos and files uploaded to them (<see cref="PageFileBytes"/>), the space everything takes together, each file
/// once (<see cref="StoredBytes"/>), and the recordings started on each of the last 30 days, today last.
/// </summary>
public sealed record WorkspaceDashboard(
    IReadOnlyDictionary<WorkspaceRole, int> MembersByRole,
    int ApiKeys,
    int Deactivated,
    int PendingInvitations,
    IReadOnlyDictionary<GuideStatus, int> GuidesByStatus,
    int GuidesInTrash,
    int Steps,
    int Screenshots,
    long ScreenshotBytes,
    int GuidesCreatedLast30Days,
    int RecordingsLast30Days,
    int OpenCommentThreads,
    IReadOnlyList<DashboardOwner> TopOwners,
    int Pages = 0,
    int PagesInTrash = 0,
    int PageFiles = 0,
    long PageFileBytes = 0,
    long StoredBytes = 0,
    IReadOnlyList<DailyCount>? RecordingsByDay = null)
{
    /// <summary>Active people, API keys left out (they are listed on their own page).</summary>
    public int Members => MembersByRole.Values.Sum();

    public int Guides => GuidesByStatus.Values.Sum();
}

/// <summary>ADM-01 (ADR 0044): counts a workspace's members, guides and storage for its dashboard.</summary>
public sealed class WorkspaceDashboardService(NabuDbContext db, TimeProvider time)
{
    public const int TopOwnerCount = 5;

    /// <summary>ADM-01 (ADR 0075): the days of the recordings chart, today included.</summary>
    public const int ChartDays = 30;

    public async Task<WorkspaceDashboard> GetAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var monthAgo = now.AddDays(-30);

        var members = await (from m in db.WorkspaceMembers.AsNoTracking()
                             join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                             where m.WorkspaceId == workspaceId
                             group m by new { m.Role, u.IsServiceAccount } into g
                             select new { g.Key.Role, g.Key.IsServiceAccount, Count = g.Count() }).ToListAsync(cancellationToken);
        var deactivated = await db.WorkspaceMembers.IncludingDeactivated().CountAsync(m => m.WorkspaceId == workspaceId && m.DeactivatedUtc != null, cancellationToken);
        var invitations = await db.Invitations.CountAsync(i => i.WorkspaceId == workspaceId && i.AcceptedUtc == null && i.RevokedUtc == null && i.ExpiresUtc > now, cancellationToken);

        // Guides in the trash are counted apart (they have no query filter of their own).
        var guides = db.Guides.AsNoTracking().Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null);
        var byStatus = await guides.GroupBy(g => g.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        var inTrash = await db.Guides.IgnoreQueryFilters().CountAsync(g => g.WorkspaceId == workspaceId && g.DeletedUtc != null, cancellationToken);
        var steps = await db.Steps.AsNoTracking().CountAsync(s => guides.Any(g => g.Id == s.GuideId) && s.Kind == StepKind.Step, cancellationToken);

        // Every screenshot the workspace keeps, trashed guides and kept originals included, each file once.
        var keys = db.Steps.IgnoreQueryFilters().Where(s => s.ImageBlobKey != null && db.Guides.IgnoreQueryFilters().Any(g => g.Id == s.GuideId && g.WorkspaceId == workspaceId)).Select(s => s.ImageBlobKey!)
            .Union(db.Steps.IgnoreQueryFilters().Where(s => s.OriginalBlobKey != null && db.Guides.IgnoreQueryFilters().Any(g => g.Id == s.GuideId && g.WorkspaceId == workspaceId)).Select(s => s.OriginalBlobKey!));
        var stored = await db.Blobs.AsNoTracking().Where(b => keys.Contains(b.Key))
            .GroupBy(b => 1).Select(g => new { Count = g.Count(), Bytes = g.Sum(b => b.Length) }).SingleOrDefaultAsync(cancellationToken);

        // ADM-01 (ADR 0075): pages, and the images, videos and files uploaded to them, trashed pages included.
        var pages = await db.Pages.AsNoTracking().CountAsync(p => p.WorkspaceId == workspaceId && p.DeletedUtc == null, cancellationToken);
        var pagesInTrash = await db.Pages.IgnoreQueryFilters().CountAsync(p => p.WorkspaceId == workspaceId && p.DeletedUtc != null, cancellationToken);
        var pageKeys = db.PageBlocks.IgnoreQueryFilters()
            .Where(b => b.FileKey != null && db.Pages.IgnoreQueryFilters().Any(p => p.Id == b.PageId && p.WorkspaceId == workspaceId))
            .Select(b => b.FileKey!);
        var pageFiles = await db.Blobs.AsNoTracking().Where(b => pageKeys.Contains(b.Key))
            .GroupBy(b => 1).Select(g => new { Count = g.Count(), Bytes = g.Sum(b => b.Length) }).SingleOrDefaultAsync(cancellationToken);
        var allKeys = keys.Union(pageKeys);
        var storedBytes = await db.Blobs.AsNoTracking().Where(b => allKeys.Contains(b.Key)).SumAsync(b => (long?)b.Length, cancellationToken) ?? 0;

        // ADM-01 (ADR 0075): recordings started on each of the last 30 days (UTC), for the chart.
        var today = DateOnly.FromDateTime(now);
        var firstDay = today.AddDays(1 - ChartDays).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var started = await db.Recordings.AsNoTracking()
            .Where(r => r.WorkspaceId == workspaceId && r.StartedUtc >= firstDay)
            .GroupBy(r => r.StartedUtc.Date)
            .Select(g => new { Day = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var perDay = started.ToDictionary(d => DateOnly.FromDateTime(d.Day), d => d.Count);
        var recordingsByDay = Enumerable.Range(0, ChartDays)
            .Select(i => today.AddDays(i + 1 - ChartDays))
            .Select(day => new DailyCount(day, perDay.GetValueOrDefault(day)))
            .ToList();

        var created = await guides.CountAsync(g => g.CreatedUtc >= monthAgo, cancellationToken);
        var recordings = await db.Recordings.AsNoTracking().CountAsync(r => r.WorkspaceId == workspaceId && r.StartedUtc >= monthAgo, cancellationToken);
        var openThreads = await db.Comments.AsNoTracking().CountAsync(c => c.WorkspaceId == workspaceId && c.ThreadId == null && c.ResolvedUtc == null && c.DeletedUtc == null, cancellationToken);
        var owners = await (from g in guides
                            join u in db.Users.AsNoTracking() on g.OwnerId equals u.Id
                            group g by new { u.Id, u.DisplayName } into owned
                            orderby owned.Count() descending, owned.Key.DisplayName
                            select new DashboardOwner(owned.Key.Id, owned.Key.DisplayName, owned.Count()))
            .Take(TopOwnerCount)
            .ToListAsync(cancellationToken);

        return new WorkspaceDashboard(
            members.Where(m => !m.IsServiceAccount).GroupBy(m => m.Role).ToDictionary(g => g.Key, g => g.Sum(m => m.Count)),
            members.Where(m => m.IsServiceAccount).Sum(m => m.Count),
            deactivated,
            invitations,
            byStatus.ToDictionary(s => s.Status, s => s.Count),
            inTrash,
            steps,
            stored?.Count ?? 0,
            stored?.Bytes ?? 0,
            created,
            recordings,
            openThreads,
            owners,
            pages,
            pagesInTrash,
            pageFiles?.Count ?? 0,
            pageFiles?.Bytes ?? 0,
            storedBytes,
            recordingsByDay);
    }
}
