using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Email;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): emails the alerts to <c>HoneyTraps:Alerts:To</c>. Each incident has one, up to
/// <see cref="HoneyTrapAlertOptions.MaxPerHour"/> in an hour; the rest are told of together, by the hourly housekeeping.
/// An alert is written in the language and time zone of the recipient's account, if they have one (L10N-06).
/// </summary>
public sealed partial class HoneyTrapAlerts(
    NabuDbContext db,
    IEmailQueue emails,
    ServerWorkspace server,
    IPublicUrls urls,
    IOptions<HoneyTrapOptions> options,
    IStringLocalizer l,
    TimeProvider time,
    ILogger<HoneyTrapAlerts> logger)
{
    /// <summary>The language of an alert to someone without an account, as of a new account (USR-01).</summary>
    private const string DefaultCulture = "en-GB";

    /// <summary>With nobody signed in, the accounts named that used the same address before.</summary>
    private const int MaxSeen = 5;

    private HoneyTrapAlertOptions Settings => options.Value.Alerts;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Queues the alerts of the incidents that have none yet. <paramref name="cloudflareError"/> is why Cloudflare's list
    /// could not be brought up to date just now, if it could not.
    /// </summary>
    public async Task SendWaitingAsync(string? cloudflareError, CancellationToken cancellationToken)
    {
        var waiting = db.HoneyTrapIncidents.Where(i => i.Alert == HoneyTrapAlert.Waiting);
        if (!await waiting.AnyAsync(cancellationToken))
        {
            return;
        }

        var hourAgo = Now.AddHours(-1);
        var sent = await db.HoneyTrapIncidents.CountAsync(i => i.Alert == HoneyTrapAlert.Sent && i.AlertedUtc > hourAgo, cancellationToken);
        var room = Math.Max(0, Settings.MaxPerHour - sent);
        var next = room == 0 ? [] : await waiting.AsNoTracking().OrderBy(i => i.OccurredUtc).Take(room).ToListAsync(cancellationToken);
        foreach (var incident in next)
        {
            var report = await ReportAsync(incident, cloudflareError, cancellationToken);
            await QueueAsync(i => i.Id == incident.Id && i.Alert == HoneyTrapAlert.Waiting, HoneyTrapAlert.Sent, envelope => HoneyTrapEmails.Triggered(l, envelope, report), cancellationToken);
        }

        if (next.Count == room && await waiting.ExecuteUpdateAsync(set => set.SetProperty(i => i.Alert, HoneyTrapAlert.Held), cancellationToken) is > 0 and var held)
        {
            LogHeld(held, Settings.MaxPerHour);
        }
    }

    /// <summary>Queues one email about the incidents that were held back.</summary>
    public async Task SendSummaryAsync(CancellationToken cancellationToken)
    {
        // Counted by the database: after an attack there may be a great many.
        var until = Now;
        System.Linq.Expressions.Expression<Func<HoneyTrapIncident, bool>> held = i => i.Alert == HoneyTrapAlert.Held && i.OccurredUtc <= until;
        var traps = await db.HoneyTrapIncidents.Where(held)
            .GroupBy(i => i.Trap)
            .Select(g => new HoneyTrapCount(g.Key, g.Count(), g.Count(i => i.UserBlocked), g.Count(i => i.AddressBlocked), g.Min(i => i.OccurredUtc), g.Max(i => i.OccurredUtc)))
            .ToListAsync(cancellationToken);
        if (traps.Count == 0)
        {
            return;
        }

        var addresses = await db.HoneyTrapIncidents.Where(held).Where(i => i.ClientIp != null)
            .GroupBy(i => i.ClientIp!)
            .OrderBy(g => g.Min(i => i.OccurredUtc))
            .Select(g => g.Key)
            .Take(HoneyTrapEmails.MaxAddresses + 1)
            .ToListAsync(cancellationToken);
        await QueueAsync(held, HoneyTrapAlert.Summarised, envelope => HoneyTrapEmails.Summary(l, envelope, traps, addresses), cancellationToken);
    }

    /// <summary>Queues a test alert, which says how Cloudflare's list was found.</summary>
    public async Task SendTestAsync(string? cloudflare, CancellationToken cancellationToken)
    {
        foreach (var message in await RenderAsync(envelope => HoneyTrapEmails.Test(l, envelope, cloudflare), cancellationToken))
        {
            emails.Queue(message);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Marks the incidents and queues their email together, so each is told of once even if two servers try.</summary>
    private async Task QueueAsync(
        System.Linq.Expressions.Expression<Func<HoneyTrapIncident, bool>> incidents,
        HoneyTrapAlert to,
        Func<HoneyTrapEnvelope, EmailMessage> render,
        CancellationToken cancellationToken)
    {
        foreach (var message in await RenderAsync(render, cancellationToken))
        {
            emails.Queue(message);
        }

        var now = Now;
        await db.InTransactionAsync(
            async ct =>
            {
                var marked = await db.HoneyTrapIncidents.Where(incidents)
                    .ExecuteUpdateAsync(set => set.SetProperty(i => i.Alert, to).SetProperty(i => i.AlertedUtc, now), ct);
                if (marked == 0)
                {
                    // Another server was first: these emails are not sent.
                    db.ChangeTracker.Clear();
                }

                return marked;
            },
            cancellationToken);
    }

    /// <summary>The email for each recipient, in their language and time zone.</summary>
    private async Task<IReadOnlyList<EmailMessage>> RenderAsync(Func<HoneyTrapEnvelope, EmailMessage> render, CancellationToken cancellationToken)
    {
        var page = (await server.FindAsync(cancellationToken))?.Slug is { } slug ? urls.Absolute($"/w/{slug}/honeytraps") : null;
        var messages = new List<EmailMessage>();
        foreach (var recipient in Settings.Recipients)
        {
            var normalized = recipient.ToUpperInvariant();
            var account = await db.Users.AsNoTracking().Where(u => u.NormalizedEmail == normalized).Select(u => new { u.Culture, u.TimeZone }).FirstOrDefaultAsync(cancellationToken);
            using (CultureScope.For(account?.Culture ?? DefaultCulture))
            {
                messages.Add(render(new HoneyTrapEnvelope(recipient, Settings.Prefix, urls.BaseUri.Authority, account?.TimeZone, page)));
            }
        }

        return messages;
    }

    private async Task<HoneyTrapReport> ReportAsync(HoneyTrapIncident incident, string? cloudflareError, CancellationToken cancellationToken)
    {
        var user = incident.UserId is { } userId
            ? await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.DisplayName, u.Email }).SingleOrDefaultAsync(cancellationToken)
            : null;
        var network = VisitorNetwork.TryParse(incident.ClientIp, out var parsed) ? parsed.ToString() : null;
        var block = incident.AddressBlocked
            ? await db.AccessBlocks.AsNoTracking().Where(b => b.Network == network).Select(b => new { b.ExpiresUtc, b.CloudflareUtc }).SingleOrDefaultAsync(cancellationToken)
            : null;
        var seen = user is null && incident.ClientIp is not null
            ? await (from s in db.UserSessions.AsNoTracking()
                     join u in db.Users.AsNoTracking() on s.UserId equals u.Id
                     where s.IpAddress == incident.ClientIp && u.Email != null
                     orderby u.DisplayName
                     select new { u.DisplayName, u.Email }).Distinct().Take(MaxSeen).ToListAsync(cancellationToken)
            : [];
        var cloudflare = options.Value.Cloudflare;
        return new HoneyTrapReport(incident)
        {
            UserName = user?.DisplayName,
            UserEmail = user?.Email,
            Network = network,
            UntilUtc = block?.ExpiresUtc,
            Cloudflare = !cloudflare.Enabled ? null
                : block?.CloudflareUtc is not null ? text => text["It is on the Zero Trust list \"{0}\".", cloudflare.ListName.Trim()]
                : cloudflareError is not null ? text => text["Not yet. {0} Nabu keeps trying.", cloudflareError]
                : text => text["Not on the Zero Trust list \"{0}\", which is full.", cloudflare.ListName.Trim()],
            SeenAtAddress = [.. seen.Select(s => HoneyTrapEmails.Person(s.DisplayName, s.Email!))],
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} honey trap alerts held back for the next summary: {MaxPerHour} were sent in the last hour")]
    private partial void LogHeld(int count, int maxPerHour);
}
