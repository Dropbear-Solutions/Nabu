using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Analytics;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Analytics;

/// <summary>ANL-01 to ANL-06 (ADR 0063): <c>Analytics</c> settings.</summary>
public sealed class AnalyticsOptions : IValidatableObject
{
    public const string SectionName = "Analytics";

    /// <summary>
    /// ANL-06: the most detailed analytics any workspace on this server may use: <c>Identified</c> (workspaces may name
    /// who read a guide), <c>Anonymous</c> (counts only) or <c>Off</c> (nothing is recorded anywhere). A workspace that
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
    /// How long single readings are kept, in days. Who read a guide (named analytics) goes back this far; the daily
    /// counts and totals are kept as long as the guide.
    /// </summary>
    [Range(1, 3650)]
    public int ViewRetentionDays { get; set; } = 90;
}

/// <summary>
/// A guide being read, as the web app saw it: the guide, its workspace and owner, who is signed in (if anyone), where
/// it was read, and what the request said about the reader (only used to tell readers apart within a day).
/// </summary>
public sealed record ViewRequest(
    Guid GuideId,
    Guid WorkspaceId,
    Guid OwnerId,
    Guid? UserId,
    ViewSource Source,
    string? Address,
    string? UserAgent,
    bool Prefetch = false);

/// <summary>
/// ANL-01, ANL-02 and ANL-06 (ADR 0063): records that a guide was read, as the workspace's analytics mode allows. Not
/// counted: link previews, prefetches and robots, the guide's owner reading it, and the same reader again within
/// <see cref="RepeatWindow"/>. Readers are told apart by a keyed hash of who they are (their account, or their address
/// and browser) under the day's salt, which is deleted when the day is over: a reader cannot be followed from one day to
/// the next. A reader is named only in a workspace whose analytics are <see cref="AnalyticsMode.Named"/>, and only if
/// they are one of its members. Recording never stops anyone reading: a failure is logged and the reading not counted.
/// </summary>
public sealed partial class GuideViewRecorder(NabuDbContext db, AnalyticsSalts salts, IOptions<AnalyticsOptions> options, TimeProvider time, ILogger<GuideViewRecorder> logger)
{
    /// <summary>The same reader reading the guide again within this time counts once.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(30);

    /// <summary>Records the reading; whether it was counted.</summary>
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
            LogNotRecorded(ex, view.GuideId);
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
        return hash[..GuideView.VisitorHashLength];
    }

    private async Task<bool> RecordCoreAsync(ViewRequest view, CancellationToken cancellationToken)
    {
        var chosen = await db.Workspaces.AsNoTracking().Where(w => w.Id == view.WorkspaceId)
            .Select(w => (AnalyticsMode?)w.AnalyticsMode).SingleOrDefaultAsync(cancellationToken);
        if (chosen is null)
        {
            return false;
        }

        // ANL-06: the server's limit wins over what the workspace chose.
        var mode = AnalyticsModes.Cap(chosen.Value, options.Value.Limit);
        if (mode == AnalyticsMode.Off)
        {
            return false;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);
        var hash = VisitorHash(await salts.ForAsync(today, cancellationToken), view.WorkspaceId, view.UserId, view.Address, view.UserAgent);
        var dayStart = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var last = await db.GuideViews.Where(v => v.GuideId == view.GuideId && v.VisitorHash == hash && v.ViewedUtc >= dayStart)
            .MaxAsync(v => (DateTime?)v.ViewedUtc, cancellationToken);
        if (last >= now - RepeatWindow)
        {
            return false;
        }

        // ANL-02: a name only for one of the workspace's own people; someone from elsewhere reading a link stays anonymous.
        Guid? named = mode == AnalyticsMode.Named && view.UserId is { } userId
            && await db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == view.WorkspaceId && m.UserId == userId, cancellationToken)
            ? userId
            : null;
        var newVisitor = last is null ? 1 : 0;
        var source = (byte)view.Source;
        await db.InTransactionAsync(
            ct => db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO [GuideViews] ([GuideId], [WorkspaceId], [ViewedUtc], [VisitorHash], [UserId], [Source])
                VALUES ({view.GuideId}, {view.WorkspaceId}, {now}, {hash}, {named}, {source});
                UPDATE [GuideViewDays] WITH (UPDLOCK, HOLDLOCK) SET [Views] = [Views] + 1, [Visitors] = [Visitors] + {newVisitor}
                WHERE [GuideId] = {view.GuideId} AND [Day] = {today};
                IF @@ROWCOUNT = 0
                    INSERT INTO [GuideViewDays] ([GuideId], [Day], [WorkspaceId], [Views], [Visitors]) VALUES ({view.GuideId}, {today}, {view.WorkspaceId}, 1, {newVisitor});
                UPDATE [GuideViewTotals] WITH (UPDLOCK, HOLDLOCK) SET [Views] = [Views] + 1, [LastViewedUtc] = {now} WHERE [GuideId] = {view.GuideId};
                IF @@ROWCOUNT = 0
                    INSERT INTO [GuideViewTotals] ([GuideId], [WorkspaceId], [Views], [LastViewedUtc]) VALUES ({view.GuideId}, {view.WorkspaceId}, 1, {now});
                """,
                ct),
            cancellationToken);
        return true;
    }

    [GeneratedRegex(@"bot\b|bot/|crawl|spider|slurp|preview|facebookexternalhit|embedly|whatsapp|outlook-ios|ms-office|microsoft office existence|curl/|wget/|python-|go-http-client|java/|okhttp|axios/|node-fetch|scrapy|libwww|httpclient", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Robots();

    [LoggerMessage(Level = LogLevel.Warning, Message = "A reading of guide {GuideId} could not be recorded; the guide was shown as usual.")]
    private partial void LogNotRecorded(Exception exception, Guid guideId);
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
