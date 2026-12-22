using Microsoft.EntityFrameworkCore;
using Nabu.Core.Events;
using Nabu.Core.HoneyTraps;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>SEC-20: a blocked IP address, as the honey traps page and the operator's commands list it.</summary>
public sealed record BlockedAddress(Guid BlockId, string Network, HoneyTrapKind Trap, DateTime CreatedUtc, DateTime? ExpiresUtc, DateTime? CloudflareUtc);

/// <summary>SEC-20: a blocked account; an API key's service account has no email address.</summary>
public sealed record BlockedUser(Guid BlockId, Guid UserId, string DisplayName, string? Email, bool IsServiceAccount, HoneyTrapKind Trap, DateTime CreatedUtc);

/// <summary>SEC-20: an incident with the name of whoever was signed in.</summary>
public sealed record HoneyTrapIncidentView(HoneyTrapIncident Incident, string? UserName, string? UserEmail);

/// <summary>
/// SEC-20 (ADR 0091): who is blocked, and letting them back in: from the honey traps page (an Owner of the server's
/// workspace) or the command line (the operator, with no actor). Letting an address back in also takes it off
/// Cloudflare's list. An account's sign-ins ended when it was blocked, so its person signs in again; its access tokens
/// and API keys were only refused, and work again.
/// </summary>
public sealed class AccessBlockService(NabuDbContext db, BlockList blocks, HoneyTrapRules rules, IDomainEvents events, IJobQueue jobs, TimeProvider time)
{
    /// <summary>The blocks taken back in one transaction.</summary>
    private const int Batch = 100;

    /// <summary>The latest blocked addresses.</summary>
    public async Task<IReadOnlyList<BlockedAddress>> AddressesAsync(int count, CancellationToken cancellationToken) =>
        await Addresses()
            .OrderByDescending(b => b.CreatedUtc)
            .Take(count)
            .Select(b => new BlockedAddress(b.Id, b.Network!, b.Trap, b.CreatedUtc, b.ExpiresUtc, b.CloudflareUtc))
            .ToListAsync(cancellationToken);

    public Task<int> CountAddressesAsync(CancellationToken cancellationToken) => Addresses().CountAsync(cancellationToken);

    /// <summary>The blocked accounts, the latest first.</summary>
    public async Task<IReadOnlyList<BlockedUser>> UsersAsync(CancellationToken cancellationToken) =>
        await (from b in db.AccessBlocks.AsNoTracking()
               join u in db.Users.AsNoTracking() on b.UserId equals u.Id
               orderby b.CreatedUtc descending
               select new BlockedUser(b.Id, u.Id, u.DisplayName, u.Email, u.IsServiceAccount, b.Trap, b.CreatedUtc)).ToListAsync(cancellationToken);

    /// <summary>The latest incidents.</summary>
    public async Task<IReadOnlyList<HoneyTrapIncidentView>> IncidentsAsync(int count, CancellationToken cancellationToken) =>
        await (from i in db.HoneyTrapIncidents.AsNoTracking()
               join u in db.Users.AsNoTracking() on i.UserId equals u.Id into people
               from u in people.DefaultIfEmpty()
               orderby i.OccurredUtc descending
               select new HoneyTrapIncidentView(i, u == null ? null : u.DisplayName, u == null ? null : u.Email)).Take(count).ToListAsync(cancellationToken);

    /// <summary>Whether the account may not sign in, asked of the database: a sign-in is rare, and must not slip through.</summary>
    public async Task<bool> IsUserBlockedAsync(Guid userId, CancellationToken cancellationToken) =>
        rules.Enabled && await db.AccessBlocks.AnyAsync(b => b.UserId == userId, cancellationToken);

    /// <summary>The block of the account with that email address or ID, or of that IP address; null when there is none.</summary>
    public async Task<Guid?> FindAsync(string whom, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(whom);
        if (VisitorNetwork.TryParse(whom, out var network))
        {
            var text = network.ToString();
            return await Addresses().Where(b => b.Network == text).Select(b => (Guid?)b.Id).SingleOrDefaultAsync(cancellationToken);
        }

        var email = whom.Trim().ToUpperInvariant();
        Guid? userId = Guid.TryParse(whom.Trim(), out var id) ? id : null;
        return await (from b in db.AccessBlocks.AsNoTracking()
                      join u in db.Users.AsNoTracking() on b.UserId equals u.Id
                      where u.NormalizedEmail == email || u.Id == userId
                      select (Guid?)b.Id).SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>Every block there is.</summary>
    public async Task<IReadOnlyList<Guid>> AllAsync(CancellationToken cancellationToken) =>
        await db.AccessBlocks.AsNoTracking().Select(b => b.Id).ToListAsync(cancellationToken);

    /// <summary>
    /// Lets whoever <paramref name="blockIds"/> block back in, and says who that is: email addresses, API keys' names and IP
    /// addresses. A block that has ended meanwhile is left out.
    /// </summary>
    public async Task<IReadOnlyList<string>> UnblockAsync(IReadOnlyList<Guid> blockIds, Guid? actorId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blockIds);
        var letIn = new List<string>();
        var offList = false;
        foreach (var batch in blockIds.Chunk(Batch))
        {
            var found = await (from b in db.AccessBlocks.AsNoTracking()
                               join u in db.Users.AsNoTracking() on b.UserId equals u.Id into people
                               from u in people.DefaultIfEmpty()
                               where batch.Contains(b.Id)
                               select new { b.Id, b.UserId, b.Network, Name = u == null ? null : u.Email ?? u.DisplayName }).ToListAsync(cancellationToken);
            foreach (var block in found)
            {
                DomainEvent done = block.UserId is { } userId ? new HoneyTrapUserUnblocked(userId) : new HoneyTrapAddressUnblocked(block.Network!);
                events.Raise(done with { ActorUserId = actorId });
            }

            var ids = found.Select(b => b.Id).ToList();
            await db.InTransactionAsync(async ct => await db.AccessBlocks.Where(b => ids.Contains(b.Id)).ExecuteDeleteAsync(ct), cancellationToken);
            db.ChangeTracker.Clear();
            letIn.AddRange(found.Select(b => b.Network ?? b.Name!));
            offList |= found.Exists(b => b.Network is not null);
        }

        if (offList)
        {
            jobs.Enqueue(new HoneyTrapFollowUpJob(ListChanged: true));
            await db.SaveChangesAsync(CancellationToken.None);
        }

        await blocks.RefreshAsync(CancellationToken.None);
        return letIn;
    }

    /// <summary>The blocks of addresses whose time is not up.</summary>
    private IQueryable<AccessBlock> Addresses()
    {
        var now = time.GetUtcNow().UtcDateTime;
        return db.AccessBlocks.AsNoTracking().Where(b => b.Network != null && (b.ExpiresUtc == null || b.ExpiresUtc > now));
    }
}
