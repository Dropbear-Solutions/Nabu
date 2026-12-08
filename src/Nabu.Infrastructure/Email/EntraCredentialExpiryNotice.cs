using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Email;
using Nabu.Core.Jobs;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Localization;

namespace Nabu.Infrastructure.Email;

/// <summary>
/// ADM-11 (ADR 0039): one day's warning that the app registration's credential expires on <see cref="ExpiresUtc"/>
/// (or has expired), to be emailed to every workspace owner and admin.
/// </summary>
public sealed record EntraCredentialExpiryNotice(bool Certificate, DateTime ExpiresUtc) : IJobPayload
{
    public static string JobType => "entra.credential_expiry";
}

/// <summary>
/// ADM-11: runs with the hourly maintenance. From <see cref="EntraCredentials.EmailDays"/> days before the credential
/// expires, and after it has, queues one notice a day. The notice's job ID is made from the day and the expiry, so
/// however many servers run this, and however often, the day's notice is queued once.
/// </summary>
internal sealed partial class EntraCredentialExpiryTask(
    EntraCredentials credentials,
    NabuDbContext db,
    IJobQueue jobs,
    TimeProvider time,
    ILogger<EntraCredentialExpiryTask> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (credentials.Status() is not { Urgency: EntraCredentialUrgency.Urgent or EntraCredentialUrgency.Expired, ExpiresOn: { } expires } status)
        {
            return;
        }

        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var job = jobs.Enqueue(new EntraCredentialExpiryNotice(status.Kind == EntraCredentialKind.Certificate, expires.UtcDateTime));
        job.Id = NoticeId(expires, today);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            LogQueued(logger, status.Kind, expires);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Today's notice is already queued (by this server earlier, or by another one).
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>The job ID of the notice for <paramref name="day"/> about a credential expiring at <paramref name="expires"/>.</summary>
    internal static Guid NoticeId(DateTimeOffset expires, DateOnly day)
    {
        var key = $"{EntraCredentialExpiryNotice.JobType}:{expires.UtcDateTime:yyyy-MM-ddTHH:mm:ss}:{day:yyyy-MM-dd}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Entra ID {Kind} expires on {ExpiresOn:u}: today's warning to workspace owners and admins is queued")]
    private static partial void LogQueued(ILogger logger, EntraCredentialKind kind, DateTimeOffset expiresOn);
}

/// <summary>ADM-11: emails the notice to every owner and admin of a workspace, in their own language and time zone.</summary>
internal sealed class EntraCredentialExpiryNoticeHandler(
    NabuDbContext db,
    IEmailQueue emails,
    IPublicUrls urls,
    IStringLocalizer l,
    TimeProvider time) : IJobHandler<EntraCredentialExpiryNotice>
{
    public async Task HandleAsync(EntraCredentialExpiryNotice payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var recipients = await (from m in db.WorkspaceMembers.AsNoTracking()
                                join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                                where m.Role >= WorkspaceRole.Admin && m.DeactivatedUtc == null && u.DeactivatedUtc == null && u.EmailConfirmed && u.Email != null
                                select new { u.Email, u.Culture, u.TimeZone })
            .Distinct()
            .ToListAsync(cancellationToken);
        var expires = DateTime.SpecifyKind(payload.ExpiresUtc, DateTimeKind.Utc);
        var left = expires - time.GetUtcNow().UtcDateTime;
        var expired = left <= TimeSpan.Zero;
        var days = Math.Max(1, (int)Math.Ceiling(left.TotalDays));
        var settings = urls.Absolute("/Workspace/Settings");
        foreach (var recipient in recipients)
        {
            using (CultureScope.For(recipient.Culture))
            {
                emails.Queue(EmailTemplates.EntraCredentialExpiring(l, recipient.Email!, payload.Certificate, expires, expired, days, recipient.TimeZone, settings));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
