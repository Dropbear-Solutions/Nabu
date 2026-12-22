using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.HoneyTraps;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using OpenIddict.Abstractions;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>SEC-20: a request that touched a honey trap, as the web app saw it.</summary>
/// <param name="Trap">The trap.</param>
/// <param name="What">What was touched (<see cref="HoneyTrapIncident.What"/>).</param>
public sealed record HoneyTrapVisit(HoneyTrapKind Trap, string What)
{
    public string? Method { get; init; }

    /// <summary>Who is signed in, if anybody.</summary>
    public Guid? UserId { get; init; }

    public IPAddress? Address { get; init; }

    /// <summary>The address is one of the trusted proxies' (DEP-18), not a visitor's.</summary>
    public bool FromProxy { get; init; }

    /// <summary>A link led the visitor there, so it may not be their own doing.</summary>
    public bool FollowedLink { get; init; }

    public string? UserAgent { get; init; }

    public string? Referrer { get; init; }

    public string? Country { get; init; }

    public string? RayId { get; init; }
}

/// <summary>SEC-20: whom a honey trap blocked.</summary>
public sealed record HoneyTrapOutcome(bool UserBlocked, bool AddressBlocked)
{
    public static HoneyTrapOutcome Nobody { get; } = new(false, false);

    public bool Blocked => UserBlocked || AddressBlocked;
}

/// <summary>
/// SEC-20 (ADR 0091): what happens when a honey trap is triggered. In one transaction the account, the IP address or both
/// are blocked, the account's sign-ins end, and the incident, its audit entry and the job that tells Cloudflare and sends
/// the alert are written; the block is in force on this server before the answer goes out. Requests of one visitor
/// are dealt with one after the other, so a scanner that asks for fifty decoys at once is one incident and one alert.
/// </summary>
public sealed partial class HoneyTrapService(
    IServiceScopeFactory scopes,
    HoneyTrapRules rules,
    IOptions<HoneyTrapOptions> options,
    BlockList blocks,
    ISignInsEnded signIns,
    TimeProvider time,
    ILogger<HoneyTrapService> logger) : IDisposable
{
    /// <summary>A visitor nobody blocks, who keeps touching the same trap, is reported once in this long.</summary>
    public static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(15);

    /// <summary>One for each visitor's turn, shared by a few: so an attack takes at most this many database connections, too.</summary>
    private readonly SemaphoreSlim[] _visitors = [.. Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1))];

    /// <summary>
    /// Acts on <paramref name="visit"/>, whether or not the visitor waits for the answer. Nothing happens when the trap is
    /// not set.
    /// </summary>
    public async Task<HoneyTrapOutcome> TriggerAsync(HoneyTrapVisit visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        if (!rules.IsSet(visit.Trap))
        {
            return HoneyTrapOutcome.Nobody;
        }

        VisitorNetwork? network = visit.Address is { } address ? VisitorNetwork.Of(address) : null;
        var visitor = _visitors[(uint)HashCode.Combine(visit.UserId, network) % (uint)_visitors.Length];
        await visitor.WaitAsync(CancellationToken.None);
        try
        {
            // An earlier request of the same visitor, which this one waited for, may have been enough.
            var known = new HoneyTrapOutcome(blocks.IsBlocked(visit.UserId), blocks.IsBlocked(visit.Address));
            return known.Blocked ? known : await ActAsync(visit, network);
        }
        finally
        {
            visitor.Release();
        }
    }

    public void Dispose()
    {
        foreach (var visitor in _visitors)
        {
            visitor.Dispose();
        }
    }

    /// <summary>Whom to block, and what held it back if that is not everybody <paramref name="block"/> names.</summary>
    internal static (HoneyTrapOutcome Outcome, HoneyTrapRestraint Restraint) Decide(HoneyTrapVisit visit, HoneyTrapBlock block, string? email, HoneyTrapRules rules)
    {
        if (block == HoneyTrapBlock.None)
        {
            return (HoneyTrapOutcome.Nobody, HoneyTrapRestraint.AlertOnly);
        }

        if (visit.FollowedLink)
        {
            return (HoneyTrapOutcome.Nobody, HoneyTrapRestraint.FollowedLink);
        }

        // Neither them nor the address they come from, or they would be shut out all the same.
        if (rules.NeverBlocksUser(email))
        {
            return (HoneyTrapOutcome.Nobody, HoneyTrapRestraint.NeverBlocked);
        }

        var signedIn = visit.UserId is not null;
        var user = signedIn && block != HoneyTrapBlock.Address;
        var alsoAddress = block is HoneyTrapBlock.Address or HoneyTrapBlock.Both || (block == HoneyTrapBlock.UserOrAddress && !signedIn);
        if (!alsoAddress)
        {
            return (new HoneyTrapOutcome(user, false), user ? HoneyTrapRestraint.None : HoneyTrapRestraint.NobodyKnown);
        }

        var restraint = visit.Address is not { } address ? HoneyTrapRestraint.NobodyKnown
            : visit.FromProxy || HoneyTrapRules.IsLocal(address) ? HoneyTrapRestraint.LocalAddress
            : rules.NeverBlocksAddress(address) ? HoneyTrapRestraint.NeverBlocked
            : HoneyTrapRestraint.None;
        return (new HoneyTrapOutcome(user, restraint == HoneyTrapRestraint.None), restraint);
    }

    private async Task<HoneyTrapOutcome> ActAsync(HoneyTrapVisit visit, VisitorNetwork? network)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var now = time.GetUtcNow().UtcDateTime;
        var email = visit.UserId is { } id ? await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Email).SingleOrDefaultAsync() : null;
        var (outcome, restraint) = Decide(visit, options.Value.BlockOf(visit.Trap), email, rules);
        var clientIp = visit.Address is null ? null : (visit.Address.IsIPv4MappedToIPv6 ? visit.Address.MapToIPv4() : visit.Address).ToString();
        if (!outcome.Blocked && await WasReportedAsync(db, visit, clientIp, now))
        {
            return outcome;
        }

        var incident = new HoneyTrapIncident
        {
            OccurredUtc = now,
            Trap = visit.Trap,
            What = Cut(visit.What, HoneyTrapIncident.WhatMaxLength) ?? string.Empty,
            Method = Cut(visit.Method, HoneyTrapIncident.MethodMaxLength),
            UserId = visit.UserId,
            ClientIp = Cut(clientIp, HoneyTrapIncident.AddressMaxLength),
            UserAgent = Cut(visit.UserAgent, HoneyTrapIncident.UserAgentMaxLength),
            Referrer = Cut(visit.Referrer, HoneyTrapIncident.ReferrerMaxLength),
            Country = Cut(visit.Country, HoneyTrapIncident.CountryMaxLength),
            RayId = Cut(visit.RayId, HoneyTrapIncident.RayIdMaxLength),
            UserBlocked = outcome.UserBlocked,
            AddressBlocked = outcome.AddressBlocked,
            Restraint = restraint,
        };
        db.HoneyTrapIncidents.Add(incident);
        if (outcome.UserBlocked && !await db.AccessBlocks.AnyAsync(b => b.UserId == visit.UserId))
        {
            db.AccessBlocks.Add(new AccessBlock { UserId = visit.UserId, Trap = visit.Trap, IncidentId = incident.Id, CreatedUtc = now });
        }

        var networkText = outcome.AddressBlocked ? network!.Value.ToString() : null;
        if (networkText is not null && !await db.AccessBlocks.AnyAsync(b => b.Network == networkText && (b.ExpiresUtc == null || b.ExpiresUtc > now)))
        {
            var duration = options.Value.AddressBlockDuration;
            db.AccessBlocks.Add(new AccessBlock
            {
                Network = networkText,
                Trap = visit.Trap,
                IncidentId = incident.Id,
                CreatedUtc = now,
                ExpiresUtc = duration == TimeSpan.Zero ? null : now + duration,
            });
        }

        scope.ServiceProvider.GetRequiredService<IJobQueue>().Enqueue(new HoneyTrapFollowUpJob());
        scope.ServiceProvider.GetRequiredService<IDomainEvents>().Raise(
            new HoneyTrapTriggered(visit.UserId, visit.Trap.ToString(), Describe(outcome)) { ActorUserId = visit.UserId });
        try
        {
            await db.InTransactionAsync(
                async ct =>
                {
                    if (networkText is not null)
                    {
                        // A block that has run out, waiting for the housekeeping to delete it.
                        await db.AccessBlocks.Where(b => b.Network == networkText && b.ExpiresUtc <= now).ExecuteDeleteAsync(ct);
                    }

                    if (outcome.UserBlocked)
                    {
                        // As when an account is deactivated (ADR 0035): every browser is signed out, and no older sign-in works again.
                        await db.Users.Where(u => u.Id == visit.UserId)
                            .ExecuteUpdateAsync(
                                set => set
                                    .SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString())
                                    .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()),
                                ct);
                        await UserSessionService.EndAllAsync(db, visit.UserId!.Value, keep: null, ct);
                    }

                    return true;
                },
                CancellationToken.None);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Another server blocked the same visitor at the same moment, and tells of it.
        }

        await blocks.RefreshAsync(CancellationToken.None);
        LogTriggered(visit.Trap, incident.Id, visit.UserId, Describe(outcome), restraint);
        if (outcome.UserBlocked)
        {
            // The browser extension's and the desktop recorder's sign-ins stop at their next use, open connections now.
            var subject = visit.UserId!.Value.ToString();
            await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>().RevokeBySubjectAsync(subject, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>().RevokeBySubjectAsync(subject, CancellationToken.None);
            await signIns.EndedAsync(visit.UserId.Value, CancellationToken.None);
        }

        return outcome;
    }

    private static Task<bool> WasReportedAsync(NabuDbContext db, HoneyTrapVisit visit, string? clientIp, DateTime now)
    {
        var since = now - RepeatInterval;
        return db.HoneyTrapIncidents.AnyAsync(i => i.OccurredUtc > since && i.Trap == visit.Trap && i.UserId == visit.UserId && i.ClientIp == clientIp);
    }

    private static string Describe(HoneyTrapOutcome outcome) => outcome switch
    {
        { UserBlocked: true, AddressBlocked: true } => "user+address",
        { UserBlocked: true } => "user",
        { AddressBlocked: true } => "address",
        _ => "nothing",
    };

    /// <summary>
    /// What a visitor sent, safe to keep and show: on one line, without control characters, and no longer than its column.
    /// </summary>
    private static string? Cut(string? text, int length)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var clean = string.Concat(text.Take(length).Select(c => char.IsControl(c) || char.IsSurrogate(c) ? '?' : c)).Trim();
        return clean.Length == 0 ? null : clean;
    }

    // Without the address and what was asked for: those are personal data, or the visitor's own words.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Honey trap {Trap} triggered (incident {IncidentId}, account {UserId}): blocked {Blocked}, restraint {Restraint}")]
    private partial void LogTriggered(HoneyTrapKind trap, Guid incidentId, Guid? userId, string blocked, HoneyTrapRestraint restraint);
}
