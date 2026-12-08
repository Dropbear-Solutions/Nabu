using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Email;
using Nabu.Core.Jobs;
using Nabu.Core.Notifications;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Localization;

namespace Nabu.Infrastructure.Notifications;

/// <summary>COL-06 (ADR 0041): emails one notification at once. Queued with the notification when its type is set to "Immediately".</summary>
public sealed record NotificationEmailJob(Guid NotificationId) : IJobPayload
{
    public static string JobType => "notification.email";
}

/// <summary>
/// COL-06 and NFR-08 (ADR 0041): emails a person the notifications that waited for the digest of <see cref="Day"/>
/// (their own local day). Its job ID is made from the person and the day, so it is queued once per person per day,
/// however many servers run the hourly task, and however often.
/// </summary>
public sealed record NotificationDigestJob(Guid UserId, DateOnly Day) : IJobPayload
{
    public static string JobType => "notification.digest";

    /// <summary>The job ID of <paramref name="userId"/>'s digest of <paramref name="day"/>.</summary>
    public static Guid IdFor(Guid userId, DateOnly day)
    {
        var key = $"{JobType}:{userId:N}:{day:yyyy-MM-dd}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }
}

/// <summary>
/// COL-06: what notification email needs: who can be emailed, how they want each type, and the step that marks
/// notifications emailed and queues the email (through the job queue and <see cref="IEmailSender"/>) in one
/// transaction, so a notification is emailed once even when two jobs reach it together.
/// </summary>
internal sealed class NotificationMail(NabuDbContext db, IEmailQueue emails, IPublicUrls urls, TimeProvider time)
{
    /// <summary>The notifications page, which every notification email links to.</summary>
    public const string PagePath = "/Account/Notifications";

    public Uri Page => urls.Absolute(PagePath);

    public Uri Absolute(string path) => urls.Absolute(path);

    /// <summary>A person who can be emailed: an active account with a confirmed address, never an API key's service account.</summary>
    public Task<Recipient?> RecipientAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.DeactivatedUtc == null && !u.IsServiceAccount && u.EmailConfirmed && u.Email != null)
            .Select(u => new Recipient(u.Id, u.Email!, u.Culture, u.TimeZone))
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>How the person wants a type emailed now: their choice, or the type's default.</summary>
    public async Task<NotificationEmail> ChoiceAsync(Guid userId, string type, CancellationToken cancellationToken) =>
        await db.NotificationPreferences.AsNoTracking()
            .Where(p => p.UserId == userId && p.Type == type)
            .Select(p => (NotificationEmail?)p.Email)
            .SingleOrDefaultAsync(cancellationToken) ?? NotificationTypes.DefaultEmail(type);

    /// <summary>
    /// Notifications not emailed yet, from <paramref name="since"/> on, whose type the person has set to the daily digest
    /// now (or that is its default). "Immediately" ones are emailed when they are made, and "Never" ones never are.
    /// </summary>
    public static IQueryable<Notification> WaitingForDigest(NabuDbContext db, DateTime since)
    {
        List<string> byDefault = [.. NotificationTypes.All.Where(t => NotificationTypes.DefaultEmail(t) == NotificationEmail.DailyDigest)];
        return db.Notifications.AsNoTracking().Where(n => n.EmailedUtc == null && n.CreatedUtc >= since
            && (db.NotificationPreferences.Any(p => p.UserId == n.UserId && p.Type == n.Type && p.Email == NotificationEmail.DailyDigest)
                || (byDefault.Contains(n.Type) && !db.NotificationPreferences.Any(p => p.UserId == n.UserId && p.Type == n.Type))));
    }

    /// <summary>
    /// Marks <paramref name="ids"/> emailed and queues <paramref name="message"/> (none: they are only marked), in one
    /// transaction. Nothing happens when another job marked any of them first: it has emailed them, and the rest wait
    /// for the next digest. Returns whether this call marked them.
    /// </summary>
    public async Task<bool> ClaimAndSendAsync(IReadOnlyCollection<Guid> ids, EmailMessage? message, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var claimed = await db.Notifications.Where(n => ids.Contains(n.Id) && n.EmailedUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(n => n.EmailedUtc, now), ct);
            if (claimed != ids.Count)
            {
                await transaction.RollbackAsync(ct);
                return false;
            }

            if (message is not null)
            {
                var jobId = emails.Queue(message);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                finally
                {
                    // A retried transaction queues the email again; the copy from the failed attempt must not be saved.
                    foreach (var entry in db.ChangeTracker.Entries<Job>().Where(e => e.Entity.Id == jobId).ToList())
                    {
                        entry.State = EntityState.Detached;
                    }
                }
            }

            await transaction.CommitAsync(ct);
            return true;
        }, cancellationToken);
    }

    public sealed record Recipient(Guid Id, string Email, string Culture, string TimeZone);
}

/// <summary>
/// COL-06: emails one notification, in the person's language. Nothing is sent when it was emailed already, when the
/// person cannot be emailed, or when its type is no longer set to "Immediately" (a digest may take it, or nobody). A
/// notification about an item the person can no longer open is marked as dealt with, and not sent.
/// </summary>
internal sealed class NotificationEmailJobHandler(
    NabuDbContext db,
    NotificationService notifications,
    NotificationMail mail,
    IStringLocalizer l) : IJobHandler<NotificationEmailJob>
{
    public async Task HandleAsync(NotificationEmailJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var notification = await db.Notifications.AsNoTracking().SingleOrDefaultAsync(n => n.Id == payload.NotificationId, cancellationToken);
        if (notification is not { EmailedUtc: null }
            || await mail.RecipientAsync(notification.UserId, cancellationToken) is not { } recipient
            || await mail.ChoiceAsync(recipient.Id, notification.Type, cancellationToken) != NotificationEmail.Immediately)
        {
            return;
        }

        EmailMessage? message = null;
        using (CultureScope.For(recipient.Culture))
        {
            var view = (await notifications.DescribeAsync(recipient.Id, [notification], cancellationToken))[0];
            if (view.Url is { } url)
            {
                message = NotificationEmails.Single(l, recipient.Email, view, mail.Absolute(url), mail.Page);
            }
        }

        await mail.ClaimAndSendAsync([notification.Id], message, cancellationToken);
    }
}

/// <summary>
/// COL-06 and NFR-08: a person's daily digest of one day. It holds the notifications that waited for the daily digest
/// and came before that day's digest moment (<see cref="DigestSchedule"/>), in the person's language and time zone.
/// Those about items the person can no longer open are left out, and marked as dealt with; when nothing is left,
/// nothing is sent.
/// </summary>
internal sealed class NotificationDigestJobHandler(
    NabuDbContext db,
    NotificationService notifications,
    NotificationMail mail,
    IOptions<NotificationOptions> options,
    IStringLocalizer l) : IJobHandler<NotificationDigestJob>
{
    public async Task HandleAsync(NotificationDigestJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (await mail.RecipientAsync(payload.UserId, cancellationToken) is not { } recipient)
        {
            return;
        }

        var moment = DigestSchedule.MomentUtc(payload.Day, recipient.TimeZone, options.Value.DigestHour);
        var waiting = await NotificationMail.WaitingForDigest(db, moment - DigestSchedule.MaxAge)
            .Where(n => n.UserId == recipient.Id && n.CreatedUtc < moment)
            .OrderBy(n => n.CreatedUtc).ThenBy(n => n.Id)
            .ToListAsync(cancellationToken);
        if (waiting.Count == 0)
        {
            return;
        }

        EmailMessage? message = null;
        using (CultureScope.For(recipient.Culture))
        {
            var shown = (await notifications.DescribeAsync(recipient.Id, waiting, cancellationToken)).Where(v => v.Url is not null).ToList();
            if (shown.Count > 0)
            {
                message = NotificationEmails.Digest(l, recipient.Email, shown, recipient.TimeZone, mail.Absolute, mail.Page, mail.Page);
            }
        }

        await mail.ClaimAndSendAsync([.. waiting.Select(n => n.Id)], message, cancellationToken);
    }
}

/// <summary>
/// COL-06 and NFR-08 (ADR 0041): runs with the hourly maintenance. For everyone with notifications waiting for the
/// daily digest from before today's digest moment where they are (<c>Notifications:DigestHour</c>, 8 by default, in
/// their own time zone), queues that day's digest. The job's ID is made from the person and their local day, so the
/// digest is queued once a day whatever runs this, and a server that was down at the digest hour sends it later that
/// day.
/// </summary>
internal sealed partial class NotificationDigestTask(
    NabuDbContext db,
    IJobQueue jobs,
    IOptions<NotificationOptions> options,
    TimeProvider time,
    ILogger<NotificationDigestTask> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var hour = options.Value.DigestHour;
        var waiting = await (from n in NotificationMail.WaitingForDigest(db, now - DigestSchedule.MaxAge)
                             join u in db.Users.AsNoTracking() on n.UserId equals u.Id
                             where u.DeactivatedUtc == null && !u.IsServiceAccount && u.EmailConfirmed && u.Email != null
                             group n.CreatedUtc by new { u.Id, u.TimeZone } into person
                             select new { person.Key.Id, person.Key.TimeZone, Oldest = person.Min() })
            .ToListAsync(cancellationToken);
        var queued = 0;
        foreach (var person in waiting)
        {
            // Before the digest hour, or only news from after today's digest moment: tomorrow's digest takes it.
            if (DigestSchedule.DueDay(now, person.TimeZone, hour) is not { } day || person.Oldest >= DigestSchedule.MomentUtc(day, person.TimeZone, hour))
            {
                continue;
            }

            var job = jobs.Enqueue(new NotificationDigestJob(person.Id, day));
            job.Id = NotificationDigestJob.IdFor(person.Id, day);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                queued++;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                // Today's digest is queued already (sent earlier today, by this server or another).
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        if (queued > 0)
        {
            LogQueued(logger, queued);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} daily notification digests queued")]
    private static partial void LogQueued(ILogger logger, int count);
}
