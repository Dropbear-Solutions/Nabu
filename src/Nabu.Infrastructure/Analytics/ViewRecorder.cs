using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Analytics;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Analytics;

/// <summary>ANL-01 to ANL-06 (ADR 0063): <c>Analytics</c> settings.</summary>
public sealed class AnalyticsOptions : IValidatableObject
{
    public const string SectionName = "Analytics";

    /// <summary>
    /// ANL-06: the most detailed analytics any workspace on this server may use: <c>Identified</c> (workspaces may name
    /// who read a guide or a page), <c>Anonymous</c> (counts only) or <c>Off</c> (nothing is recorded anywhere). A workspace that
    /// chose more than this runs under this, and what was recorded before follows (names removed, or readings deleted).
    /// </summary>
    public string MaxMode { get; set; } = "Identified";

    /// <summary>The limit as a mode; the most detailed when <see cref="MaxMode"/> is not understood (start-up refuses that).</summary>
    public AnalyticsMode Limit => AnalyticsModes.ParseLimit(MaxMode) ?? AnalyticsMode.Named;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (AnalyticsModes.ParseLimit(MaxMode) is null)
        {
            yield return new ValidationResult(
                $"Analytics:MaxMode is '{MaxMode}'. Use Identified, Anonymous or Off.", [nameof(MaxMode)]);
        }
    }

    /// <summary>
    /// How long single readings are kept, in days. Who read a guide or a page (named analytics) goes back this far; the
    /// daily counts and totals are kept as long as the guide or page.
    /// </summary>
    [Range(1, 3650)]
    public int ViewRetentionDays { get; set; } = 90;
}

/// <summary>
/// A guide or (ADR 0074) a page being read, as the web app saw it: the item, its workspace and owner, who is signed in
/// (if anyone), where it was read, and what the request said about the reader (only used to tell readers apart within
/// a day). ANL-01 (ADR 0080): and how a guide was shown (<see cref="Mode"/>; null for a page).
/// </summary>
public sealed record ViewRequest(
    ItemRef Item,
    Guid WorkspaceId,
    Guid OwnerId,
    Guid? UserId,
    ViewSource Source,
    string? Address,
    string? UserAgent,
    bool Prefetch = false,
    ViewerMode? Mode = null);

/// <summary>
/// ADR 0074: the tables a guide's or a page's readings are kept in. Each kind has its own three, with the same columns
/// but for the item's own ID, so readings go with their guide or page; everything else about them is shared.
/// </summary>
internal sealed record ViewTables(string Readings, string Days, string Totals, string ItemColumn, bool HasMode)
{
    public static ViewTables Guides { get; } = new("GuideViews", "GuideViewDays", "GuideViewTotals", "GuideId", HasMode: true);

    public static ViewTables Pages { get; } = new("PageViews", "PageViewDays", "PageViewTotals", "PageId", HasMode: false);

    /// <summary>Guides and pages are read and counted; a folder is not.</summary>
    public static ViewTables Of(ItemType type) => type switch
    {
        ItemType.Guide => Guides,
        ItemType.Page => Pages,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Only guides and pages are read."),
    };
}

/// <summary>
/// ANL-01, ANL-02 and ANL-06 (ADR 0063; pages as guides, ADR 0074; through the outbox, ADR 0080): decides, in the
/// request that showed a guide or a page, whether the reading may be counted, and hands it to the outbox
/// (<see cref="ItemViewed"/>) with no more than the workspace's analytics mode allows; <see cref="AnalyticsSubscriber"/>
/// writes it. Not counted: link previews, prefetches and robots, the item's owner reading it, a workspace whose
/// analytics are off, and the same reader again within <see cref="RepeatWindow"/>. Readers are told apart by a keyed
/// hash of who they are (their account, or their address and browser) under the day's salt, which is deleted when the
/// day is over: a reader cannot be followed from one day to the next. The hash is made here, so the address and
/// browser never leave the request. A reader is named only in a workspace whose analytics are
/// <see cref="AnalyticsMode.Named"/>, and only if they are one of its members. Recording never stops anyone reading: a
/// failure is logged and the reading not counted.
/// </summary>
public sealed partial class ViewRecorder(
    NabuDbContext db,
    AnalyticsSalts salts,
    IDomainEvents events,
    IOptions<AnalyticsOptions> options,
    TimeProvider time,
    ILogger<ViewRecorder> logger)
{
    /// <summary>The same reader reading the item again within this time counts once.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(30);

    /// <summary>Hands the reading to the outbox if it may be counted; whether it did.</summary>
    public async Task<bool> RecordAsync(ViewRequest? view, CancellationToken cancellationToken)
    {
        if (view is null || view.Prefetch || IsRobot(view.UserAgent) || view.UserId == view.OwnerId)
        {
            return false;
        }

        try
        {
            return await RecordCoreAsync(view, cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            LogNotRecorded(ex, view.Item.Type, view.Item.Id);
            return false;
        }
    }

    /// <summary>Link previews (Slack, Teams, mail scanners), search engines and scripts, by what they call themselves.</summary>
    public static bool IsRobot(string? userAgent) => string.IsNullOrWhiteSpace(userAgent) || Robots().IsMatch(userAgent);

    /// <summary>
    /// The reader's hash for the day: HMAC-SHA-256 under the day's salt of the workspace and the reader (their account,
    /// or their address and browser), cut to 16 bytes. The same reader on another day, or in another workspace, has
    /// another hash.
    /// </summary>
    public static byte[] VisitorHash(byte[] salt, Guid workspaceId, Guid? userId, string? address, string? userAgent)
    {
        var who = userId is { } id ? "u:" + id.ToString("N") : "a:" + (address ?? string.Empty) + "|" + (userAgent ?? string.Empty);
        var hash = HMACSHA256.HashData(salt, Encoding.UTF8.GetBytes(workspaceId.ToString("N") + "|" + who));
        return hash[..ItemView.VisitorHashLength];
    }

    /// <summary>ANL-06: the mode a workspace runs under (what it chose, within the server's limit); null for none.</summary>
    internal static async Task<AnalyticsMode?> ModeAsync(NabuDbContext db, AnalyticsOptions options, Guid workspaceId, CancellationToken cancellationToken)
    {
        var chosen = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId)
            .Select(w => (AnalyticsMode?)w.AnalyticsMode).SingleOrDefaultAsync(cancellationToken);
        return chosen is { } mode ? AnalyticsModes.Cap(mode, options.Limit) : null;
    }

    /// <summary>Whether the reader with <paramref name="hash"/> read the item from <paramref name="from"/> on.</summary>
    private static Task<bool> ReadSinceAsync(NabuDbContext db, ItemRef item, byte[] hash, DateTime from, CancellationToken cancellationToken)
    {
        var id = item.Id;
        return item.Type == ItemType.Page
            ? db.PageViews.AnyAsync(v => v.PageId == id && v.VisitorHash == hash && v.ViewedUtc >= from, cancellationToken)
            : db.GuideViews.AnyAsync(v => v.GuideId == id && v.VisitorHash == hash && v.ViewedUtc >= from, cancellationToken);
    }

    private async Task<bool> RecordCoreAsync(ViewRequest view, CancellationToken cancellationToken)
    {
        // ANL-06: the server's limit wins over what the workspace chose; with analytics off, nothing goes anywhere.
        var mode = await ModeAsync(db, options.Value, view.WorkspaceId, cancellationToken);
        if (mode is null or AnalyticsMode.Off)
        {
            return false;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);
        var hash = VisitorHash(await salts.ForAsync(today, cancellationToken), view.WorkspaceId, view.UserId, view.Address, view.UserAgent);

        // A reader reading it again soon makes no event at all (the subscriber checks again, in case two came at once).
        if (await ReadSinceAsync(db, view.Item, hash, now - RepeatWindow, cancellationToken))
        {
            return false;
        }

        // ANL-02: a name only for one of the workspace's own people; someone from elsewhere reading a link stays anonymous.
        Guid? named = mode == AnalyticsMode.Named && view.UserId is { } userId
            && await db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == view.WorkspaceId && m.UserId == userId, cancellationToken)
            ? userId
            : null;

        // One small outbox row, written at once: showing a guide changes nothing else.
        await events.PublishAsync(
            new ItemViewed(view.Item.Type, view.Item.Id, now, hash, named, view.Source, view.Mode) { WorkspaceId = view.WorkspaceId },
            cancellationToken);
        return true;
    }

    [GeneratedRegex(@"bot\b|bot/|crawl|spider|slurp|preview|facebookexternalhit|embedly|whatsapp|outlook-ios|ms-office|microsoft office existence|curl/|wget/|python-|go-http-client|java/|okhttp|axios/|node-fetch|scrapy|libwww|httpclient", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Robots();

    [LoggerMessage(Level = LogLevel.Warning, Message = "A reading of {ItemType} {ItemId} could not be recorded; it was shown as usual.")]
    private partial void LogNotRecorded(Exception exception, ItemType itemType, Guid itemId);
}

/// <summary>
/// ADR 0063: the salt of each day (UTC) that readers' hashes are made with: random, made by the first reading of the
/// day and kept in the database so every server and restart uses the same one, and deleted once the day is over
/// (<see cref="AnalyticsCleanupTask"/>). The current day's is cached.
/// </summary>
public sealed class AnalyticsSalts(IServiceScopeFactory scopes) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateOnly Day, byte[] Salt)? _current;

    public async Task<byte[]> ForAsync(DateOnly day, CancellationToken cancellationToken)
    {
        if (_current is { } cached && cached.Day == day)
        {
            return cached.Salt;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_current is { } again && again.Day == day)
            {
                return again.Salt;
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            var fresh = RandomNumberGenerator.GetBytes(AnalyticsSalt.Length);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO [AnalyticsSalts] ([Day], [Salt]) SELECT {day}, {fresh}
                WHERE NOT EXISTS (SELECT 1 FROM [AnalyticsSalts] WITH (UPDLOCK, HOLDLOCK) WHERE [Day] = {day})
                """,
                cancellationToken);
            var salt = await db.AnalyticsSalts.AsNoTracking().Where(s => s.Day == day).Select(s => s.Salt).SingleAsync(cancellationToken);
            _current = (day, salt);
            return salt;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
