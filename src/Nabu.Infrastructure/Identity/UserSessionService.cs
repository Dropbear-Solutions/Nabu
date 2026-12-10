using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Identity;

/// <summary>SEC-12: one of a person's signed-in browsers, as their list of sessions shows it.</summary>
public sealed record UserSessionView(Guid Id, DateTime CreatedUtc, DateTime LastSeenUtc, DateTime? ExpiresUtc, string? UserAgent, string? IpAddress);

/// <summary>
/// SEC-12 (ADR 0038): a person's server-side sign-in sessions (the sign-in cookie holds only a session's ID). Ending a
/// session deletes it, so that browser's next request is not signed in. Only the person's own sessions can be listed
/// or ended; any other ID is "not found". Connections opened with an ended session close too (<see cref="ISignInsEnded"/>).
/// </summary>
public sealed partial class UserSessionService(NabuDbContext db, ISignInsEnded signIns, TimeProvider time, ILogger<UserSessionService> logger)
{
    /// <summary>The person's sessions that have not expired, the most recently used first.</summary>
    public async Task<IReadOnlyList<UserSessionView>> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return await db.UserSessions.AsNoTracking()
            .Where(s => s.UserId == userId && (s.ExpiresUtc == null || s.ExpiresUtc > now))
            .OrderByDescending(s => s.LastSeenUtc)
            .ThenByDescending(s => s.CreatedUtc)
            .Select(s => new UserSessionView(s.Id, s.CreatedUtc, s.LastSeenUtc, s.ExpiresUtc, s.UserAgent, s.IpAddress))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Ends one of the person's sessions. False when they have no session with that ID.</summary>
    public async Task<bool> EndAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var ended = await db.UserSessions.Where(s => s.Id == sessionId && s.UserId == userId).ExecuteDeleteAsync(cancellationToken) == 1;
        if (ended)
        {
            LogEnded(sessionId, userId);
            await signIns.EndedAsync(userId, CancellationToken.None);
        }

        return ended;
    }

    /// <summary>Ends every session of the person except <paramref name="keep"/> (the one they are using); returns how many.</summary>
    public async Task<int> EndOthersAsync(Guid userId, Guid? keep, CancellationToken cancellationToken)
    {
        var ended = await EndAllAsync(db, userId, keep, cancellationToken);
        LogEndedOthers(ended, userId);
        if (ended > 0)
        {
            await signIns.EndedAsync(userId, CancellationToken.None);
        }

        return ended;
    }

    /// <summary>
    /// Ends the person's sessions, all of them or all but <paramref name="keep"/>, in the caller's transaction if it has
    /// one (USR-08: deactivating an account).
    /// </summary>
    internal static Task<int> EndAllAsync(NabuDbContext db, Guid userId, Guid? keep, CancellationToken cancellationToken) =>
        keep is { } current
            ? db.UserSessions.Where(s => s.UserId == userId && s.Id != current).ExecuteDeleteAsync(cancellationToken)
            : db.UserSessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} of user {UserId} ended from the list of sessions")]
    private partial void LogEnded(Guid sessionId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} other sessions of user {UserId} ended")]
    private partial void LogEndedOthers(int count, Guid userId);
}

/// <summary>SEC-12 (ADR 0038): hourly, deletes sessions whose cookie has expired (safe on several servers at once).</summary>
internal sealed partial class UserSessionCleanupTask(NabuDbContext db, TimeProvider time, ILogger<UserSessionCleanupTask> logger) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var deleted = await db.UserSessions.Where(s => s.ExpiresUtc != null && s.ExpiresUtc <= now).ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
        {
            LogDeleted(deleted);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} expired sign-in sessions")]
    private partial void LogDeleted(int count);
}
