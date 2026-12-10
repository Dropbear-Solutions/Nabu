using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Analytics;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Analytics;

/// <summary>One day (UTC) of readings: how many, and by how many different readers that day.</summary>
public sealed record ViewDay(DateOnly Day, int Views, int Visitors);

/// <summary>ANL-02: one of the workspace's people who read a guide or a page, within the time readings are kept.</summary>
public sealed record ItemReader(Guid UserId, string Name, int Views, DateTime LastViewedUtc);

/// <summary>ANL-01 (ADR 0080): how many of a guide's readings showed it in one way.</summary>
public sealed record ModeViews(ViewerMode Mode, int Views);

/// <summary>
/// ANL-01 and ANL-02: a guide's or (ADR 0074) a page's readings. <see cref="Visitors"/> adds up each day's different
/// readers, so someone who comes back on another day counts again (ADR 0063). <see cref="Readers"/> is null unless the
/// workspace names readers and the person asking manages the item. ANL-01 (ADR 0080): <see cref="Modes"/> says how a
/// guide was shown in the readings of the period that are kept, every mode in order (null for a page).
/// </summary>
public sealed record ItemAnalytics(
    AnalyticsMode Mode,
    int Period,
    long TotalViews,
    DateTime? LastViewedUtc,
    int Views,
    int Visitors,
    IReadOnlyList<ViewDay> Days,
    IReadOnlyList<ItemReader>? Readers)
{
    public IReadOnlyList<ModeViews>? Modes { get; init; }
}

/// <summary>ANL-03: a guide or (ADR 0074) a page among the most or least read of the period.</summary>
public sealed record ItemRanking(ItemRef Item, string Title, int Views, int Visitors, DateTime? LastViewedUtc);

/// <summary>
/// ANL-01 and ANL-03: the workspace's readings over the period, with its most and least read guides and pages (ADR
/// 0074: one list of both, each marked with its kind).
/// </summary>
public sealed record WorkspaceAnalytics(
    AnalyticsMode Mode,
    int Period,
    int Views,
    int Visitors,
    int GuidesRead,
    int PagesRead,
    IReadOnlyList<ViewDay> Days,
    IReadOnlyList<ItemRanking> MostViewed,
    IReadOnlyList<ItemRanking> LeastViewed);

/// <summary>
/// ANL-01 to ANL-03 (ADR 0063; pages as guides, ADR 0074): reports over the last 7, 30 or 90 days, today included, from
/// the daily counts; who read a guide or a page from the readings kept. Callers check who may see them: an item's
/// report needs Edit, its readers Manage, the workspace's report an Owner or Admin.
/// </summary>
public sealed class AnalyticsReports(NabuDbContext db, IOptions<AnalyticsOptions> options, TimeProvider time)
{
    public const int DefaultPeriod = 30;

    /// <summary>How many guides and pages each ranking lists.</summary>
    public const int RankingSize = 10;

    /// <summary>The most readers an item's report names.</summary>
    public const int MaxReaders = 200;

    /// <summary>The periods a report can cover, in days.</summary>
    public static IReadOnlyList<int> Periods { get; } = [7, 30, 90];

    /// <summary>The period asked for, or 30 days when it is not one of <see cref="Periods"/>.</summary>
    public static int PeriodOf(int? days) => days is { } d && Periods.Contains(d) ? d : DefaultPeriod;

    /// <summary>ANL-01 and ANL-02: a guide's or a page's report.</summary>
    public async Task<ItemAnalytics> ForItemAsync(ItemRef item, Guid workspaceId, int days, bool withReaders, CancellationToken cancellationToken)
    {
        var id = item.Id;
        switch (item.Type)
        {
            case ItemType.Guide:
                var readings = db.GuideViews.Where(v => v.GuideId == id);
                var report = await ForItemAsync(
                    readings, db.GuideViewDays.Where(d => d.GuideId == id), db.GuideViewTotals.Where(t => t.GuideId == id),
                    workspaceId, days, withReaders, cancellationToken);
                return report with { Modes = await ModesAsync(readings, days, cancellationToken) };
            case ItemType.Page:
                return await ForItemAsync(
                    db.PageViews.Where(v => v.PageId == id), db.PageViewDays.Where(d => d.PageId == id), db.PageViewTotals.Where(t => t.PageId == id),
                    workspaceId, days, withReaders, cancellationToken);
            default:
                throw new ArgumentOutOfRangeException(nameof(item), item.Type, "Only guides and pages are read.");
        }
    }

    /// <summary>
    /// ANL-01 (ADR 0080): how a guide was shown in its readings of the period, from the readings kept
    /// (<c>Analytics:ViewRetentionDays</c>); readings from before Nabu recorded it are left out.
    /// </summary>
    private async Task<IReadOnlyList<ModeViews>> ModesAsync(IQueryable<GuideView> readings, int days, CancellationToken cancellationToken)
    {
        var since = Range(days).From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var counts = await readings.AsNoTracking().Where(v => v.ViewedUtc >= since && v.Mode != null)
            .GroupBy(v => v.Mode!.Value).Select(g => new { Mode = g.Key, Views = g.Count() })
            .ToListAsync(cancellationToken);
        return [.. Enum.GetValues<ViewerMode>().Select(mode => new ModeViews(mode, counts.FirstOrDefault(c => c.Mode == mode)?.Views ?? 0))];
    }

    public async Task<WorkspaceAnalytics> ForWorkspaceAsync(Guid workspaceId, int days, CancellationToken cancellationToken)
    {
        var (from, to) = Range(days);
        var mode = await ModeAsync(workspaceId, cancellationToken);
        var guideDays = db.GuideViewDays.AsNoTracking().Where(d => d.WorkspaceId == workspaceId && d.Day >= from && d.Day <= to);
        var pageDays = db.PageViewDays.AsNoTracking().Where(d => d.WorkspaceId == workspaceId && d.Day >= from && d.Day <= to);
        var perDay = (await PerDayAsync(guideDays, cancellationToken)).Concat(await PerDayAsync(pageDays, cancellationToken))
            .GroupBy(d => d.Day).Select(g => new ViewDay(g.Key, g.Sum(d => d.Views), g.Sum(d => d.Visitors))).ToList();
        var guidesRead = await guideDays.Select(d => d.GuideId).Distinct().CountAsync(cancellationToken);
        var pagesRead = await pageDays.Select(d => d.PageId).Distinct().CountAsync(cancellationToken);

        // Guides and pages in the trash are left out of the rankings; archived ones only out of the least read, as
        // nobody is meant to read them. Each kind is ranked on its own and the two lists merged: the first ten of both
        // are among the first ten of each.
        var guides = await RankAsync(
            ItemType.Guide,
            db.Guides.AsNoTracking().Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null)
                .Select(g => new Candidate { Id = g.Id, Title = g.Title, Archived = g.Status == GuideStatus.Archived, UpdatedUtc = g.UpdatedUtc }),
            guideDays.GroupBy(d => d.GuideId).Select(g => new Tally { ItemId = g.Key, Views = g.Sum(d => d.Views), Visitors = g.Sum(d => d.Visitors) }),
            db.GuideViewTotals.Select(t => new LastRead { ItemId = t.GuideId, LastViewedUtc = t.LastViewedUtc }),
            cancellationToken);
        var pages = await RankAsync(
            ItemType.Page,
            db.Pages.AsNoTracking().Where(p => p.WorkspaceId == workspaceId && p.DeletedUtc == null)
                .Select(p => new Candidate { Id = p.Id, Title = p.Title, Archived = p.Status == GuideStatus.Archived, UpdatedUtc = p.UpdatedUtc }),
            pageDays.GroupBy(d => d.PageId).Select(g => new Tally { ItemId = g.Key, Views = g.Sum(d => d.Views), Visitors = g.Sum(d => d.Visitors) }),
            db.PageViewTotals.Select(t => new LastRead { ItemId = t.PageId, LastViewedUtc = t.LastViewedUtc }),
            cancellationToken);
        var most = guides.Most.Concat(pages.Most)
            .OrderByDescending(r => r.Ranking.Views).ThenBy(r => r.Ranking.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(RankingSize).Select(r => r.Ranking);
        var least = guides.Least.Concat(pages.Least)
            .OrderBy(r => r.Ranking.Views).ThenBy(r => r.UpdatedUtc)
            .Take(RankingSize).Select(r => r.Ranking);

        return new WorkspaceAnalytics(
            mode,
            days,
            perDay.Sum(d => d.Views),
            perDay.Sum(d => d.Visitors),
            guidesRead,
            pagesRead,
            Fill(from, to, perDay),
            [.. most],
            [.. least]);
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

    /// <summary>One item's report from its readings, daily counts and total, whichever kind of item it is.</summary>
    private async Task<ItemAnalytics> ForItemAsync<TView, TDay, TTotal>(
        IQueryable<TView> readings,
        IQueryable<TDay> daily,
        IQueryable<TTotal> totals,
        Guid workspaceId,
        int days,
        bool withReaders,
        CancellationToken cancellationToken)
        where TView : ItemView
        where TDay : ItemViewDay
        where TTotal : ItemViewTotal
    {
        var (from, to) = Range(days);
        var mode = await ModeAsync(workspaceId, cancellationToken);
        var total = await totals.AsNoTracking().Select(t => new { t.Views, t.LastViewedUtc }).SingleOrDefaultAsync(cancellationToken);
        var rows = await daily.AsNoTracking().Where(d => d.Day >= from && d.Day <= to)
            .Select(d => new ViewDay(d.Day, d.Views, d.Visitors)).ToListAsync(cancellationToken);

        IReadOnlyList<ItemReader>? readers = null;
        if (withReaders && mode == AnalyticsMode.Named)
        {
            var perReader = readings.AsNoTracking().Where(v => v.UserId != null)
                .GroupBy(v => v.UserId!.Value)
                .Select(g => new { UserId = g.Key, Views = g.Count(), Last = g.Max(v => v.ViewedUtc) });
            var named = await (from r in perReader
                               join u in db.Users on r.UserId equals u.Id
                               orderby r.Last descending
                               select new { u.Id, u.DisplayName, r.Views, r.Last })
                .Take(MaxReaders).ToListAsync(cancellationToken);
            readers = [.. named.Select(r => new ItemReader(r.Id, r.DisplayName, r.Views, DateTime.SpecifyKind(r.Last, DateTimeKind.Utc)))];
        }

        return new ItemAnalytics(
            mode,
            days,
            total?.Views ?? 0,
            total is null ? null : DateTime.SpecifyKind(total.LastViewedUtc, DateTimeKind.Utc),
            rows.Sum(r => r.Views),
            rows.Sum(r => r.Visitors),
            Fill(from, to, rows),
            readers);
    }

    private static async Task<List<ViewDay>> PerDayAsync<TDay>(IQueryable<TDay> days, CancellationToken cancellationToken)
        where TDay : ItemViewDay =>
        await days.GroupBy(d => d.Day).Select(g => new ViewDay(g.Key, g.Sum(d => d.Views), g.Sum(d => d.Visitors))).ToListAsync(cancellationToken);

    /// <summary>ANL-03: the most and least read of one kind of item, from its live items, its period's tallies and its totals.</summary>
    private static async Task<(List<Ranked> Most, List<Ranked> Least)> RankAsync(
        ItemType type,
        IQueryable<Candidate> live,
        IQueryable<Tally> period,
        IQueryable<LastRead> totals,
        CancellationToken cancellationToken)
    {
        var most = await (from c in live
                          join p in period on c.Id equals p.ItemId
                          orderby p.Views descending, c.Title
                          select new { c.Id, c.Title, p.Views, p.Visitors, c.UpdatedUtc, Last = totals.Where(t => t.ItemId == c.Id).Select(t => (DateTime?)t.LastViewedUtc).FirstOrDefault() })
            .Take(RankingSize).ToListAsync(cancellationToken);
        var least = await (from c in live
                           where !c.Archived
                           let views = period.Where(p => p.ItemId == c.Id).Select(p => (int?)p.Views).FirstOrDefault() ?? 0
                           let visitors = period.Where(p => p.ItemId == c.Id).Select(p => (int?)p.Visitors).FirstOrDefault() ?? 0
                           orderby views, c.UpdatedUtc
                           select new { c.Id, c.Title, Views = views, Visitors = visitors, c.UpdatedUtc, Last = totals.Where(t => t.ItemId == c.Id).Select(t => (DateTime?)t.LastViewedUtc).FirstOrDefault() })
            .Take(RankingSize).ToListAsync(cancellationToken);
        return (
            [.. most.Select(r => new Ranked(new ItemRanking(new ItemRef(type, r.Id), r.Title, r.Views, r.Visitors, Utc(r.Last)), r.UpdatedUtc))],
            [.. least.Select(r => new Ranked(new ItemRanking(new ItemRef(type, r.Id), r.Title, r.Views, r.Visitors, Utc(r.Last)), r.UpdatedUtc))]);
    }

    private static DateTime? Utc(DateTime? at) => at is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;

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

    /// <summary>A guide or a page that may be ranked, whichever it is.</summary>
    private sealed class Candidate
    {
        public Guid Id { get; init; }

        public string Title { get; init; } = string.Empty;

        public bool Archived { get; init; }

        public DateTime UpdatedUtc { get; init; }
    }

    /// <summary>An item's readings over the period.</summary>
    private sealed class Tally
    {
        public Guid ItemId { get; init; }

        public int Views { get; init; }

        public int Visitors { get; init; }
    }

    /// <summary>When an item was last read.</summary>
    private sealed class LastRead
    {
        public Guid ItemId { get; init; }

        public DateTime LastViewedUtc { get; init; }
    }

    /// <summary>A ranking with what orders the least read: the item's last change.</summary>
    private sealed record Ranked(ItemRanking Ranking, DateTime UpdatedUtc);
}

/// <summary>
/// ADR 0063: readings of guides and (ADR 0074) pages older than <c>Analytics:ViewRetentionDays</c> are deleted (their
/// daily counts stay), and so is every day's salt once the day is over, so no reader's hash can be made again.
/// </summary>
internal sealed partial class AnalyticsCleanupTask(NabuDbContext db, IOptions<AnalyticsOptions> options, TimeProvider time, ILogger<AnalyticsCleanupTask> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var cutoff = now.AddDays(-options.Value.ViewRetentionDays);
        var views = await db.GuideViews.Where(v => v.ViewedUtc < cutoff).ExecuteDeleteAsync(cancellationToken)
            + await db.PageViews.Where(v => v.ViewedUtc < cutoff).ExecuteDeleteAsync(cancellationToken);
        var today = DateOnly.FromDateTime(now);
        await db.AnalyticsSalts.Where(s => s.Day < today).ExecuteDeleteAsync(cancellationToken);

        // ADR 0080: a reading's outbox message is not kept once it is counted (the reading itself is).
        await db.OutboxMessages.Where(m => m.Type == ItemViewed.Name && m.DispatchedUtc != null).ExecuteDeleteAsync(cancellationToken);

        // ANL-06: when the operator lowers Analytics:MaxMode, what was recorded beyond it goes too: names under
        // Anonymous, every single reading under Off (the daily counts stay, as when a workspace makes the same choice).
        switch (options.Value.Limit)
        {
            case AnalyticsMode.Off:
                views += await db.GuideViews.ExecuteDeleteAsync(cancellationToken) + await db.PageViews.ExecuteDeleteAsync(cancellationToken);
                break;
            case AnalyticsMode.Anonymous:
                await db.GuideViews.Where(v => v.UserId != null).ExecuteUpdateAsync(s => s.SetProperty(v => v.UserId, (Guid?)null), cancellationToken);
                await db.PageViews.Where(v => v.UserId != null).ExecuteUpdateAsync(s => s.SetProperty(v => v.UserId, (Guid?)null), cancellationToken);
                break;
        }

        if (views > 0)
        {
            LogDeleted(views);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} readings of guides and pages older than the analytics retention.")]
    private partial void LogDeleted(int count);
}
