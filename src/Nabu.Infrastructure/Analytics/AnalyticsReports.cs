using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Analytics;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Analytics;

/// <summary>One day (UTC) of readings: how many, and by how many different readers that day.</summary>
public sealed record ViewDay(DateOnly Day, int Views, int Visitors);

/// <summary>ANL-02: one of the workspace's people who read a guide, within the time readings are kept.</summary>
public sealed record GuideReader(Guid UserId, string Name, int Views, DateTime LastViewedUtc);

/// <summary>
/// ANL-01 and ANL-02: a guide's readings. <see cref="Visitors"/> adds up each day's different readers, so someone who
/// comes back on another day counts again (ADR 0063). <see cref="Readers"/> is null unless the workspace names readers
/// and the person asking manages the guide.
/// </summary>
public sealed record GuideAnalytics(
    AnalyticsMode Mode,
    int Period,
    long TotalViews,
    DateTime? LastViewedUtc,
    int Views,
    int Visitors,
    IReadOnlyList<ViewDay> Days,
    IReadOnlyList<GuideReader>? Readers);

/// <summary>ANL-03: a guide among the most or least read of the period.</summary>
public sealed record GuideRanking(Guid GuideId, string Title, int Views, int Visitors, DateTime? LastViewedUtc);

/// <summary>ANL-01 and ANL-03: the workspace's readings over the period, with its most and least read guides.</summary>
public sealed record WorkspaceAnalytics(
    AnalyticsMode Mode,
    int Period,
    int Views,
    int Visitors,
    int GuidesRead,
    IReadOnlyList<ViewDay> Days,
    IReadOnlyList<GuideRanking> MostViewed,
    IReadOnlyList<GuideRanking> LeastViewed);

/// <summary>
/// ANL-01 to ANL-03 (ADR 0063): reports over the last 7, 30 or 90 days, today included, from the daily counts; who read a
/// guide from the readings kept. Callers check who may see them: a guide's report needs Edit, its readers Manage, the
/// workspace's report an Owner or Admin.
/// </summary>
public sealed class AnalyticsReports(NabuDbContext db, IOptions<AnalyticsOptions> options, TimeProvider time)
{
    public const int DefaultPeriod = 30;

    /// <summary>How many guides each ranking lists.</summary>
    public const int RankingSize = 10;

    /// <summary>The most readers a guide's report names.</summary>
    public const int MaxReaders = 200;

    /// <summary>The periods a report can cover, in days.</summary>
    public static IReadOnlyList<int> Periods { get; } = [7, 30, 90];

    /// <summary>The period asked for, or 30 days when it is not one of <see cref="Periods"/>.</summary>
    public static int PeriodOf(int? days) => days is { } d && Periods.Contains(d) ? d : DefaultPeriod;

    public async Task<GuideAnalytics> ForGuideAsync(Guid guideId, Guid workspaceId, int days, bool withReaders, CancellationToken cancellationToken)
    {
        var (from, to) = Range(days);
        var mode = await ModeAsync(workspaceId, cancellationToken);
        var total = await db.GuideViewTotals.AsNoTracking().Where(t => t.GuideId == guideId)
            .Select(t => new { t.Views, t.LastViewedUtc }).SingleOrDefaultAsync(cancellationToken);
        var rows = await db.GuideViewDays.AsNoTracking().Where(d => d.GuideId == guideId && d.Day >= from && d.Day <= to)
            .Select(d => new ViewDay(d.Day, d.Views, d.Visitors)).ToListAsync(cancellationToken);

        IReadOnlyList<GuideReader>? readers = null;
        if (withReaders && mode == AnalyticsMode.Named)
        {
            var perReader = db.GuideViews.AsNoTracking().Where(v => v.GuideId == guideId && v.UserId != null)
                .GroupBy(v => v.UserId!.Value)
                .Select(g => new { UserId = g.Key, Views = g.Count(), Last = g.Max(v => v.ViewedUtc) });
            var named = await (from r in perReader
                              join u in db.Users on r.UserId equals u.Id
                              orderby r.Last descending
                              select new { u.Id, u.DisplayName, r.Views, r.Last })
                .Take(MaxReaders).ToListAsync(cancellationToken);
            readers = [.. named.Select(r => new GuideReader(r.Id, r.DisplayName, r.Views, DateTime.SpecifyKind(r.Last, DateTimeKind.Utc)))];
        }

        return new GuideAnalytics(
            mode,
            days,
            total?.Views ?? 0,
            total is null ? null : DateTime.SpecifyKind(total.LastViewedUtc, DateTimeKind.Utc),
            rows.Sum(r => r.Views),
            rows.Sum(r => r.Visitors),
            Fill(from, to, rows),
            readers);
    }

    public async Task<WorkspaceAnalytics> ForWorkspaceAsync(Guid workspaceId, int days, CancellationToken cancellationToken)
    {
        var (from, to) = Range(days);
        var mode = await ModeAsync(workspaceId, cancellationToken);
        var period = db.GuideViewDays.AsNoTracking().Where(d => d.WorkspaceId == workspaceId && d.Day >= from && d.Day <= to);
        var perDay = await period.GroupBy(d => d.Day)
            .Select(g => new ViewDay(g.Key, g.Sum(d => d.Views), g.Sum(d => d.Visitors))).ToListAsync(cancellationToken);
        var guidesRead = await period.Select(d => d.GuideId).Distinct().CountAsync(cancellationToken);

        // Guides in the trash are left out of the rankings; archived ones only out of the least read, as nobody is meant to.
        var perGuide = period.GroupBy(d => d.GuideId).Select(g => new { GuideId = g.Key, Views = g.Sum(d => d.Views), Visitors = g.Sum(d => d.Visitors) });
        var live = db.Guides.AsNoTracking().Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null);
        var most = await (from g in live
                          join p in perGuide on g.Id equals p.GuideId
                          orderby p.Views descending, g.Title
                          select new GuideRanking(g.Id, g.Title, p.Views, p.Visitors, db.GuideViewTotals.Where(t => t.GuideId == g.Id).Select(t => (DateTime?)t.LastViewedUtc).FirstOrDefault()))
            .Take(RankingSize).ToListAsync(cancellationToken);
        var least = await (from g in live
                           where g.Status != GuideStatus.Archived
                           let views = perGuide.Where(p => p.GuideId == g.Id).Select(p => (int?)p.Views).FirstOrDefault() ?? 0
                           let visitors = perGuide.Where(p => p.GuideId == g.Id).Select(p => (int?)p.Visitors).FirstOrDefault() ?? 0
                           orderby views, g.UpdatedUtc
                           select new GuideRanking(g.Id, g.Title, views, visitors, db.GuideViewTotals.Where(t => t.GuideId == g.Id).Select(t => (DateTime?)t.LastViewedUtc).FirstOrDefault()))
            .Take(RankingSize).ToListAsync(cancellationToken);

        return new WorkspaceAnalytics(
            mode,
            days,
            perDay.Sum(d => d.Views),
            perDay.Sum(d => d.Visitors),
            guidesRead,
            Fill(from, to, perDay),
            [.. most.Select(Utc)],
            [.. least.Select(Utc)]);
    }

    /// <summary>Every day of the period, oldest first, with no readings where there were none.</summary>
    public static IReadOnlyList<ViewDay> Fill(DateOnly from, DateOnly to, IEnumerable<ViewDay> days)
    {
        var known = days.ToDictionary(d => d.Day);
        var filled = new List<ViewDay>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            filled.Add(known.TryGetValue(day, out var found) ? found : new ViewDay(day, 0, 0));
        }

        return filled;
    }

    private static GuideRanking Utc(GuideRanking ranking) =>
        ranking with { LastViewedUtc = ranking.LastViewedUtc is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null };

    private (DateOnly From, DateOnly To) Range(int days)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        return (today.AddDays(1 - PeriodOf(days)), today);
    }

    /// <summary>ANL-06: the mode the workspace runs under: what it chose, within the server's limit.</summary>
    private async Task<AnalyticsMode> ModeAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        AnalyticsModes.Cap(
            await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.AnalyticsMode).SingleOrDefaultAsync(cancellationToken),
            options.Value.Limit);
}

/// <summary>
/// ADR 0063: readings older than <c>Analytics:ViewRetentionDays</c> are deleted (their daily counts stay), and so is
/// every day's salt once the day is over, so no reader's hash can be made again.
/// </summary>
internal sealed partial class AnalyticsCleanupTask(NabuDbContext db, IOptions<AnalyticsOptions> options, TimeProvider time, ILogger<AnalyticsCleanupTask> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var cutoff = now.AddDays(-options.Value.ViewRetentionDays);
        var views = await db.GuideViews.Where(v => v.ViewedUtc < cutoff).ExecuteDeleteAsync(cancellationToken);
        var today = DateOnly.FromDateTime(now);
        await db.AnalyticsSalts.Where(s => s.Day < today).ExecuteDeleteAsync(cancellationToken);

        // ANL-06: when the operator lowers Analytics:MaxMode, what was recorded beyond it goes too: names under
        // Anonymous, every single reading under Off (the daily counts stay, as when a workspace makes the same choice).
        switch (options.Value.Limit)
        {
            case AnalyticsMode.Off:
                views += await db.GuideViews.ExecuteDeleteAsync(cancellationToken);
                break;
            case AnalyticsMode.Anonymous:
                await db.GuideViews.Where(v => v.UserId != null).ExecuteUpdateAsync(s => s.SetProperty(v => v.UserId, (Guid?)null), cancellationToken);
                break;
        }

        if (views > 0)
        {
            LogDeleted(views);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} guide readings older than the analytics retention.")]
    private partial void LogDeleted(int count);
}
