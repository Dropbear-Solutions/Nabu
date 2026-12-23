using System.Collections.Frozen;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): who is blocked now, kept in memory because every request asks. It is read again as soon as this
/// server blocks someone or lets them in, and every <see cref="BlockListRefresh.Interval"/> for what other servers and
/// the operator's commands did. With honey traps switched off nobody is blocked, whatever the database says.
/// </summary>
public sealed class BlockList(IServiceScopeFactory scopes, HoneyTrapRules rules, TimeProvider time) : IDisposable
{
    /// <summary>
    /// The most addresses blocked at once, the latest: someone with a large IPv6 network could otherwise have more and more
    /// of them blocked until reading the list held everybody up. The housekeeping deletes the rest.
    /// </summary>
    public const int MaxAddresses = 10_000;

    private readonly SemaphoreSlim _reading = new(1, 1);

    private volatile Blocks _blocks = new(FrozenDictionary<VisitorNetwork, DateTime>.Empty, FrozenSet<Guid>.Empty);

    /// <summary>Whether requests from <paramref name="address"/> are refused.</summary>
    public bool IsBlocked(IPAddress? address) =>
        rules.Enabled
        && address is not null
        && _blocks.Networks.Count > 0
        && _blocks.Networks.TryGetValue(VisitorNetwork.Of(address), out var until)
        && until > time.GetUtcNow().UtcDateTime;

    /// <summary>Whether the account is refused.</summary>
    public bool IsBlocked(Guid? userId) => rules.Enabled && userId is { } id && _blocks.Users.Contains(id);

    /// <summary>Reads the blocks from the database again, unless honey traps are switched off.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (!rules.Enabled)
        {
            return;
        }

        // One at a time, each reading after the one before it: a slow, older answer never replaces a newer one.
        await _reading.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            var users = await db.AccessBlocks.AsNoTracking().Where(b => b.UserId != null).Select(b => b.UserId!.Value).ToListAsync(cancellationToken);
            var addresses = await db.AccessBlocks.AsNoTracking().Where(b => b.Network != null)
                .OrderByDescending(b => b.CreatedUtc)
                .Take(MaxAddresses)
                .Select(b => new { b.Network, b.ExpiresUtc })
                .ToListAsync(cancellationToken);
            var networks = new Dictionary<VisitorNetwork, DateTime>();
            foreach (var row in addresses)
            {
                if (VisitorNetwork.TryParse(row.Network, out var network))
                {
                    networks[network] = row.ExpiresUtc ?? DateTime.MaxValue;
                }
            }

            _blocks = new Blocks(networks.ToFrozenDictionary(), users.ToFrozenSet());
        }
        finally
        {
            _reading.Release();
        }
    }

    public void Dispose() => _reading.Dispose();

    private sealed record Blocks(FrozenDictionary<VisitorNetwork, DateTime> Networks, FrozenSet<Guid> Users);
}

/// <summary>SEC-20: reads the <see cref="BlockList"/> again every few seconds, while honey traps are on.</summary>
public sealed partial class BlockListRefresh(BlockList blocks, HoneyTrapRules rules, TimeProvider time, ILogger<BlockListRefresh> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!rules.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await blocks.RefreshAsync(stoppingToken);
                }
#pragma warning disable CA1031 // While the database is briefly unavailable, those known to be blocked stay blocked.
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The list of blocked accounts and addresses could not be read again; the last one known stays in force")]
    private partial void LogFailed(Exception exception);
}
