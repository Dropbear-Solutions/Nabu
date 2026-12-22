using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): what follows a honey trap, or a block that ends: Cloudflare's list is brought up to date, then the
/// alerts that wait are sent, saying whether that worked. One run does it for every incident so far; those queued
/// meanwhile then find nothing left to do, so that an attack from many addresses is not as many calls to Cloudflare.
/// </summary>
/// <param name="ListChanged">A block has ended, so an entry has to come off the list, which nothing else in the database tells.</param>
public sealed record HoneyTrapFollowUpJob(bool ListChanged = false) : IJobPayload
{
    public static string JobType => "honey_trap.follow_up";

    /// <summary>For about an hour while Cloudflare refuses; then the hourly housekeeping starts again.</summary>
    public static int MaxAttempts => 8;

    /// <summary>What the stored payload of a job with <see cref="ListChanged"/> says.</summary>
    internal const string ComparesList = "\"listChanged\":true";
}

/// <summary>SEC-20: how this server's last try to bring Cloudflare's list up to date went, for the honey traps page.</summary>
public sealed class CloudflareStatus
{
    private volatile Attempt? _last;

    /// <summary>The last try since the server started, and why it failed if it did.</summary>
    public Attempt? Last => _last;

    internal void Note(DateTime utc, string? error) => _last = new Attempt(utc, error);

    public sealed record Attempt(DateTime Utc, string? Error);
}

internal sealed class HoneyTrapFollowUpJobHandler(
    NabuDbContext db,
    CloudflareAddressList cloudflare,
    CloudflareStatus status,
    HoneyTrapAlerts alerts,
    HoneyTrapRules rules,
    IOptions<HoneyTrapOptions> options,
    TimeProvider time) : IJobHandler<HoneyTrapFollowUpJob>
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task HandleAsync(HoneyTrapFollowUpJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        CloudflareException? failure = null;
        if (options.Value.Cloudflare.Enabled && (payload.ListChanged || await db.UnlistedAsync(rules, options.Value, Now, cancellationToken)))
        {
            try
            {
                failure = await SyncAsync(cancellationToken);
            }
            catch (CloudflareException ex)
            {
                // The alerts do not wait for Cloudflare: the visitor is blocked here already.
                failure = ex;
            }

            status.Note(Now, failure?.Message);
        }

        if (rules.Enabled)
        {
            await alerts.SendWaitingAsync(failure?.Message, cancellationToken);
        }

        if (failure is not null)
        {
            // The queue tries again, waiting longer each time.
            throw new CloudflareException(failure.Message, failure);
        }
    }

    /// <summary>
    /// Puts the blocked addresses on Cloudflare's list, takes the others off, and notes which are on it. Switched off, none
    /// are. Returns why Cloudflare did not take some of them, if so.
    /// </summary>
    private async Task<CloudflareException?> SyncAsync(CancellationToken cancellationToken)
    {
        var blocked = await db.ToList(rules, options.Value, Now).Select(b => new { b.Id, b.Network, b.ExpiresUtc }).ToListAsync(cancellationToken);
        var networks = blocked.ToDictionary(b => b.Id, b => VisitorNetwork.TryParse(b.Network, out var network) ? network : default);
        var sync = await cloudflare.SyncAsync([.. blocked.Select(b => new AddressToList(networks[b.Id], b.ExpiresUtc))], cancellationToken);
        var onList = blocked.Where(b => sync.Listed.Contains(networks[b.Id])).Select(b => b.Id).ToList();
        var now = Now;
        await db.AccessBlocks.Where(b => b.CloudflareUtc == null && onList.Contains(b.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.CloudflareUtc, now), cancellationToken);
        await db.AccessBlocks.Where(b => b.CloudflareUtc != null && !onList.Contains(b.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.CloudflareUtc, (DateTime?)null), cancellationToken);
        return sync.Refusal;
    }
}

/// <summary>
/// SEC-20: hourly. Deletes the blocks that have run out and incidents older than <c>HoneyTraps:RetentionDays</c>, sends
/// the summary of the alerts that were held back, and has Cloudflare's list compared with the blocks there are.
/// </summary>
internal sealed partial class HoneyTrapHousekeeping(
    NabuDbContext db,
    HoneyTrapAlerts alerts,
    HoneyTrapRules rules,
    IJobQueue jobs,
    IOptions<HoneyTrapOptions> options,
    TimeProvider time,
    ILogger<HoneyTrapHousekeeping> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ended = await db.AccessBlocks.Where(b => b.ExpiresUtc <= now).ExecuteDeleteAsync(cancellationToken);
        var oldest = await db.AccessBlocks.Where(b => b.Network != null).OrderByDescending(b => b.CreatedUtc).Select(b => (DateTime?)b.CreatedUtc).Skip(BlockList.MaxAddresses).FirstOrDefaultAsync(cancellationToken);
        if (oldest is not null)
        {
            ended += await db.AccessBlocks.Where(b => b.Network != null && b.CreatedUtc <= oldest).ExecuteDeleteAsync(cancellationToken);
        }

        if (ended > 0)
        {
            LogEnded(ended);
        }

        var cutoff = now.AddDays(-Math.Max(1, options.Value.RetentionDays));
        await db.HoneyTrapIncidents.Where(i => i.OccurredUtc < cutoff).ExecuteDeleteAsync(cancellationToken);
        if (rules.Enabled)
        {
            await alerts.SendSummaryAsync(cancellationToken);
        }

        if (options.Value.Cloudflare.Enabled)
        {
            await CompareListAsync(now, cancellationToken);
        }
    }

    /// <summary>
    /// Has Cloudflare's list compared with what should be on it, whatever went wrong before or was changed there by hand,
    /// unless a job that does so waits already (to try again, say). Switched off, only until nothing of Nabu's is left on it.
    /// </summary>
    private async Task CompareListAsync(DateTime now, CancellationToken cancellationToken)
    {
        var followUps = db.Jobs.Where(j => j.Type == HoneyTrapFollowUpJob.JobType);
        if (await followUps.AnyAsync(j => (j.Status == JobStatus.Pending || j.Status == JobStatus.Running) && j.PayloadJson.Contains(HoneyTrapFollowUpJob.ComparesList), cancellationToken))
        {
            return;
        }

        // The new one does what those that gave up were for.
        var failed = await followUps.Where(j => j.Status == JobStatus.Failed).ExecuteDeleteAsync(cancellationToken);
        if (failed > 0 || rules.Enabled || await db.UnlistedAsync(rules, options.Value, now, cancellationToken))
        {
            jobs.Enqueue(new HoneyTrapFollowUpJob(ListChanged: true));
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} blocks of IP addresses have ended: their time is up, or there are too many later ones")]
    private partial void LogEnded(int count);
}

/// <summary>SEC-20: which of the blocked addresses belong on Cloudflare's list.</summary>
internal static class CloudflareQueries
{
    /// <summary>The latest blocks of addresses, as many as the list takes; none while honey traps are switched off.</summary>
    public static IQueryable<AccessBlock> ToList(this NabuDbContext db, HoneyTrapRules rules, HoneyTrapOptions options, DateTime now)
    {
        var on = rules.Enabled;
        return db.AccessBlocks.AsNoTracking()
            .Where(b => on && b.Network != null && (b.ExpiresUtc == null || b.ExpiresUtc > now))
            .OrderByDescending(b => b.CreatedUtc)
            .Take(options.Cloudflare.MaxEntries);
    }

    /// <summary>Whether an address is missing from the list, or (switched off) still on it.</summary>
    public static async Task<bool> UnlistedAsync(this NabuDbContext db, HoneyTrapRules rules, HoneyTrapOptions options, DateTime now, CancellationToken cancellationToken) =>
        rules.Enabled
            ? await db.ToList(rules, options, now).AnyAsync(b => b.CloudflareUtc == null, cancellationToken)
            : await db.AccessBlocks.AnyAsync(b => b.CloudflareUtc != null, cancellationToken);
}
