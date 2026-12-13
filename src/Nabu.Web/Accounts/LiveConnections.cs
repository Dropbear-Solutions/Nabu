using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-12 and USR-08 (ADRs 0038 and 0035): the SignalR connections open on this server, with the person and the sign-in
/// session each was opened with. A WebSocket is authenticated once, when it opens, so ending a session or deactivating
/// an account does not reach it by itself. When a person's sign-ins end (<see cref="ISignInsEnded"/>) their connections
/// whose session is gone, or whose account is deactivated, are closed at once; <see cref="LiveConnectionSweep"/> checks
/// every connection each minute too, for sign-ins that end some other way (they expire, or the operator signs someone
/// out from the command line). A closed page falls back to polling, which is refused like any other request.
/// </summary>
internal sealed partial class LiveConnections(IServiceScopeFactory scopes, TimeProvider time, ILogger<LiveConnections> logger) : ISignInsEnded
{
    /// <summary>The IDs a database query checks at a time.</summary>
    private const int Batch = 500;

    private readonly ConcurrentDictionary<string, Connection> _connections = new(StringComparer.Ordinal);

    /// <summary>How many connections are open.</summary>
    public int Count => _connections.Count;

    /// <summary>Keeps a connection that has just opened, with its person and, when it has one, its session.</summary>
    public void Add(HubCallerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.User?.FindUserId() is { } userId)
        {
            _connections[context.ConnectionId] = new Connection(userId, context.GetHttpContext()?.CurrentSessionId(), context);
        }
    }

    /// <summary>Forgets a connection that has closed.</summary>
    public void Remove(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>
    /// Closes the person's connections whose sign-in has ended. The change that ended it is already saved, so a failure
    /// here is only logged: the next sweep closes them.
    /// </summary>
    public async Task EndedAsync(Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            await CloseEndedAsync([.. _connections.Values.Where(c => c.UserId == userId)], cancellationToken);
        }
#pragma warning disable CA1031 // The sweep tries again; the person's sign-out has happened either way.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogFailed(ex, userId);
        }
    }

    /// <summary>Closes every connection whose sign-in has ended; returns how many.</summary>
    public Task<int> SweepAsync(CancellationToken cancellationToken) => CloseEndedAsync([.. _connections.Values], cancellationToken);

    private async Task<int> CloseEndedAsync(IReadOnlyList<Connection> connections, CancellationToken cancellationToken)
    {
        if (connections.Count == 0)
        {
            return 0;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var now = time.GetUtcNow().UtcDateTime;
        var deactivated = new HashSet<Guid>();
        foreach (var batch in connections.Select(c => c.UserId).Distinct().Chunk(Batch))
        {
            deactivated.UnionWith(await db.Users.AsNoTracking()
                .Where(u => batch.Contains(u.Id) && u.DeactivatedUtc != null)
                .Select(u => u.Id)
                .ToListAsync(cancellationToken));
        }

        var live = new HashSet<Guid>();
        foreach (var batch in connections.Select(c => c.SessionId).OfType<Guid>().Distinct().Chunk(Batch))
        {
            live.UnionWith(await db.UserSessions.AsNoTracking()
                .Where(s => batch.Contains(s.Id) && (s.ExpiresUtc == null || s.ExpiresUtc > now))
                .Select(s => s.Id)
                .ToListAsync(cancellationToken));
        }

        var closed = 0;
        foreach (var connection in connections.Where(c => deactivated.Contains(c.UserId) || (c.SessionId is { } session && !live.Contains(session))))
        {
            Remove(connection.Context.ConnectionId);
            connection.Context.Abort();
            closed++;
        }

        if (closed > 0)
        {
            LogClosed(closed);
        }

        return closed;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} live connections closed: their sign-in has ended")]
    private partial void LogClosed(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The live connections of user {UserId} could not be checked; the next sweep closes them")]
    private partial void LogFailed(Exception exception, Guid userId);

    private sealed record Connection(Guid UserId, Guid? SessionId, HubCallerContext Context);
}

/// <summary>The hubs keep their connections in <see cref="LiveConnections"/>, so they close when the sign-in ends.</summary>
internal abstract class NabuHub(LiveConnections connections) : Hub
{
    public override async Task OnConnectedAsync()
    {
        connections.Add(Context);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }
}

/// <summary>Each minute, closes the connections whose sign-in has ended in a way nobody was told of (see <see cref="LiveConnections"/>).</summary>
internal sealed partial class LiveConnectionSweep(LiveConnections connections, TimeProvider time, ILogger<LiveConnectionSweep> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await connections.SweepAsync(stoppingToken);
                }
#pragma warning disable CA1031 // A database that is briefly unavailable must not stop the sweep.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    LogFailed(ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live connections could not be checked; trying again in a minute")]
    private partial void LogFailed(Exception exception);
}
