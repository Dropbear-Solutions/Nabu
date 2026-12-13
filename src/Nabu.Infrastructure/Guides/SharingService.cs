using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Guides;

/// <summary>A member a guide is shared with (SHR-01). <see cref="MaxPermission"/> is what their role allows.</summary>
public sealed record SharedPerson(Guid UserId, string DisplayName, string Email, WorkspaceRole Role, SharePermission Permission, SharePermission MaxPermission);

/// <summary>A member the guide could be shared with: not its owner, not an admin, not already shared with.</summary>
public sealed record ShareCandidate(Guid UserId, string DisplayName, string Email, WorkspaceRole Role, SharePermission MaxPermission);

/// <summary>
/// A guide's active share link (SHR-02). <see cref="Url"/> is null in the rare case the stored token can no longer be
/// decrypted (the server's Data Protection keys were lost): the link still works for people who have it, but it
/// can only be revoked and replaced.
/// </summary>
public sealed record ShareLinkView(Guid Id, Uri? Url, LinkAccess Access, string CreatedBy, DateTime CreatedUtc, bool HasPassword = false, DateTime? ExpiresUtc = null, bool IsExpired = false, Uri? EmbedUrl = null, IReadOnlyList<string>? EmbedSites = null);

/// <summary>
/// SHR-02, SHR-04 and SHR-05: what to change about a guide's link. Null and false leave a setting as it is: a new
/// <see cref="Password"/> replaces the old one, and <see cref="ExpiresUtc"/> must be in the future.
/// </summary>
/// <remarks>
/// ADM-03 and SHR-05 (ADR 0075): <see cref="EndOfDayAfter"/> gives, for the current UTC time and a number of days, the
/// end of the day that many days after today in the person's time zone; the workspace's longest expiry is counted with
/// it (in UTC when it is null). SHR-06 (ADR 0075): <see cref="EmbedSites"/> replaces the sites that may show the guide
/// through the link, in addition to the workspace's (empty for none; null leaves them as they are).
/// </remarks>
public sealed record LinkSettings(
    LinkAccess? Access = null,
    string? Password = null,
    bool RemovePassword = false,
    DateTime? ExpiresUtc = null,
    bool RemoveExpiry = false,
    Func<DateTime, int, DateTime>? EndOfDayAfter = null,
    IReadOnlyList<string>? EmbedSites = null);

/// <summary>SHR-04: a link as a visitor unlocked it: the link, and the password it was unlocked with.</summary>
public readonly record struct ShareLinkKey(Guid LinkId, Guid PasswordStamp);

/// <summary>SHR-04: what giving a link's password did.</summary>
public enum UnlockOutcome
{
    /// <summary>No such link for this visitor (as <see cref="ShareLinkStatus.NotFound"/>).</summary>
    NotFound,

    /// <summary>The link has no password: it opens anyway.</summary>
    NotNeeded,

    /// <summary>The password is wrong.</summary>
    Wrong,

    /// <summary>Too many wrong passwords for this link lately, from this address or from all: none is checked until the wait is over.</summary>
    TooManyAttempts,

    Unlocked,
}

/// <summary>
/// SHR-04 (ADR 0060): wrong passwords per link and client address on this server. After <see cref="PerAddress"/>
/// within <see cref="Window"/>, that address is refused for that link until the window ends, while other readers can
/// still open it; after <see cref="PerLink"/> from all addresses together, the link refuses everyone until its window
/// ends, so guessing from many addresses gets nowhere either. The per-address rate limit covers the rest.
/// </summary>
public sealed class ShareLinkPasswordAttempts(TimeProvider time)
{
    /// <summary>Wrong passwords from one address that shut that address out of the link for a while.</summary>
    public const int PerAddress = 10;

    /// <summary>Wrong passwords from every address together that shut the link for everyone for a while.</summary>
    public const int PerLink = 100;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<(Guid Link, string Client), (int Count, DateTime Since)> _byAddress = new();
    private readonly ConcurrentDictionary<Guid, (int Count, DateTime Since)> _byLink = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public bool IsLockedOut(Guid linkId, string client) =>
        Reached(_byLink, linkId, PerLink) || Reached(_byAddress, (linkId, client), PerAddress);

    public void Fail(Guid linkId, string client)
    {
        Count(_byAddress, (linkId, client));
        Count(_byLink, linkId);
    }

    private bool Reached<TKey>(ConcurrentDictionary<TKey, (int Count, DateTime Since)> failures, TKey key, int limit)
        where TKey : notnull =>
        failures.TryGetValue(key, out var f) && f.Count >= limit && Now - f.Since < Window;

    private void Count<TKey>(ConcurrentDictionary<TKey, (int Count, DateTime Since)> failures, TKey key)
        where TKey : notnull
    {
        var now = Now;
        failures.AddOrUpdate(key, (1, now), (_, f) => now - f.Since >= Window ? (1, now) : (f.Count + 1, f.Since));
        if (failures.Count > 10_000)
        {
            foreach (var (stale, f) in failures)
            {
                if (now - f.Since >= Window)
                {
                    failures.TryRemove(stale, out _);
                }
            }
        }
    }
}

public enum ShareLinkStatus
{
    /// <summary>No such link, revoked or expired, the guide was deleted, or a workspace link opened by a non-member.</summary>
    NotFound,

    /// <summary>SHR-04: the link asks for a password, which this visitor has not given (or gave for an earlier one).</summary>
    PasswordRequired,

    /// <summary>A workspace link opened by someone who is not signed in.</summary>
    SignInRequired,

    /// <summary>The link opens the guide for this visitor.</summary>
    Open,
}

/// <summary>
/// What a share link token gives the visitor. <see cref="Guide"/> (or, ADR 0074, <see cref="Page"/>) is set only when
/// <see cref="Status"/> is Open; <see cref="Access"/> says whether the link was for members of the item's workspace
/// only, and <see cref="Type"/> what the link opens.
/// </summary>
public sealed record ShareLinkResolution(ShareLinkStatus Status, Guid LinkId = default, Guide? Guide = null, LinkAccess Access = LinkAccess.Workspace, Guid WorkspaceId = default)
{
    public static ShareLinkResolution NotFound { get; } = new(ShareLinkStatus.NotFound);

    /// <summary>ADR 0074: the page a link to a page opens.</summary>
    public Core.Pages.Page? Page { get; init; }

    public ItemType Type { get; init; } = ItemType.Guide;
}

/// <summary>
/// SHR-01 and SHR-02: who a guide is shared with, and its share link. Only people who can manage the guide (its
/// owner, workspace owners and admins) change either; every command checks that again. Shares go only to members of
/// the guide's workspace, and a member's role caps them (a Viewer never edits). A guide has at most one active
/// link; it only ever grants reading, and a reader through a link gets flattened, blur-safe images only (PRV-02).
/// ADR 0074: a page has a link by the same code (<see cref="IItemAccess"/>), with the same password, expiry, embed
/// and workspace rules; it opens the page's own blocks, never more of the workspace.
/// </summary>
public sealed class SharingService(
    NabuDbContext db,
    IDataProtectionProvider dataProtection,
    IPublicUrls urls,
    IDomainEvents events,
    ShareLinkPasswordAttempts attempts,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<SharingService> logger)
{
    // NFR-09 (ADR 0073, ASVS 11.4.2): as account passwords; a link's older hash is replaced when it is next unlocked.
    private static readonly PasswordHasher<ShareLink> Hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = PasswordHashing.IterationCount }));

    /// <summary>Data Protection purpose for stored link tokens (kept so the link can be copied again).</summary>
    public const string ProtectionPurpose = "Nabu.ShareLinks.v1";

    public const int MaxCandidates = 10;
    public const int MaxQueryLength = 100;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private IDataProtector Protector => dataProtection.CreateProtector(ProtectionPurpose);

    /// <summary>The application-relative address of the viewer for a link token.</summary>
    public static string LinkPath(string token) => "/s/" + token;

    /// <summary>SHR-06 (ADR 0060): the address other sites frame to show the guide of a link anyone can open.</summary>
    public static string EmbedPath(string token) => "/embed/" + token;

    /// <summary>The members the guide is shared with, by name.</summary>
    public async Task<IReadOnlyList<SharedPerson>> GetSharesAsync(GuideAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return [];
        }

        var guide = access.Guide;
        var rows = await (from s in UserGrants(guide.Id)
                          join m in db.WorkspaceMembers.AsNoTracking().Where(m => m.WorkspaceId == guide.WorkspaceId) on s.PrincipalId equals m.UserId
                          join u in db.Users.AsNoTracking() on s.PrincipalId equals u.Id
                          orderby u.DisplayName, u.Email
                          select new { u.Id, u.DisplayName, u.Email, m.Role, s.Level })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => new SharedPerson(r.Id, r.DisplayName, r.Email ?? string.Empty, r.Role, GuidePermissions.ToShare(r.Level), GuidePermissions.MaxShare(r.Role)))];
    }

    /// <summary>
    /// Members the guide can still be shared with whose name or email contains <paramref name="query"/> (all of them,
    /// by name, when it is empty), at most <see cref="MaxCandidates"/>. These routes are for people: API keys are given
    /// access through the access routes, where they are marked as keys (SEC-08, ADR 0037).
    /// </summary>
    public async Task<IReadOnlyList<ShareCandidate>> FindCandidatesAsync(GuideAccess access, string? query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return [];
        }

        var guide = access.Guide;
        var text = (query ?? string.Empty).Trim();
        if (text.Length > MaxQueryLength)
        {
            text = text[..MaxQueryLength];
        }

        var members = from m in db.WorkspaceMembers.AsNoTracking()
                      where m.WorkspaceId == guide.WorkspaceId
                          && m.Role < WorkspaceRole.Admin
                          && m.UserId != guide.OwnerId
                          && !UserGrants(guide.Id).Any(s => s.PrincipalId == m.UserId)
                      join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                      where !u.IsServiceAccount
                      select new { u.Id, u.DisplayName, u.Email, m.Role };
        if (text.Length > 0)
        {
            // EF Core escapes LIKE wildcards in the parameter, so the text is matched literally.
            members = members.Where(x => x.DisplayName.Contains(text) || (x.Email != null && x.Email.Contains(text)));
        }

        var rows = await members.OrderBy(x => x.DisplayName).ThenBy(x => x.Email).Take(MaxCandidates).ToListAsync(cancellationToken);
        return [.. rows.Select(r => new ShareCandidate(r.Id, r.DisplayName, r.Email ?? string.Empty, r.Role, GuidePermissions.MaxShare(r.Role)))];
    }

    /// <summary>
    /// LIB-09: members guides can be shared with in bulk (Editors, Viewers and Guests, not the person asking; owners and
    /// admins already manage everything), whose name or email contains <paramref name="query"/>, at most
    /// <see cref="MaxCandidates"/>. Each guide is checked again when it is shared. API keys are not offered (SEC-08).
    /// </summary>
    public async Task<IReadOnlyList<ShareCandidate>> FindWorkspaceCandidatesAsync(Guid workspaceId, Guid userId, WorkspaceRole role, string? query, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanRecord(role))
        {
            return [];
        }

        var text = (query ?? string.Empty).Trim();
        if (text.Length > MaxQueryLength)
        {
            text = text[..MaxQueryLength];
        }

        var members = from m in db.WorkspaceMembers.AsNoTracking()
                      where m.WorkspaceId == workspaceId && m.UserId != userId && m.Role < WorkspaceRole.Admin
                      join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                      where !u.IsServiceAccount
                      select new { u.Id, u.DisplayName, u.Email, m.Role };
        if (text.Length > 0)
        {
            members = members.Where(x => x.DisplayName.Contains(text) || (x.Email != null && x.Email.Contains(text)));
        }

        var rows = await members.OrderBy(x => x.DisplayName).ThenBy(x => x.Email).Take(MaxCandidates).ToListAsync(cancellationToken);
        return [.. rows.Select(r => new ShareCandidate(r.Id, r.DisplayName, r.Email ?? string.Empty, r.Role, GuidePermissions.MaxShare(r.Role)))];
    }

    /// <summary>Shares the guide with a member, or changes what an existing share allows (SHR-01).</summary>
    public async Task<OperationResult<SharedPerson>> ShareAsync(GuideAccess access, Guid userId, SharePermission permission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return OperationResult<SharedPerson>.Fail(l["Only the guide's owner and workspace admins can share it."]);
        }

        if (!Enum.IsDefined(permission))
        {
            return OperationResult<SharedPerson>.Fail(l["Choose View or Edit."]);
        }

        var guide = access.Guide;
        var target = await (from m in db.WorkspaceMembers.AsNoTracking()
                            where m.WorkspaceId == guide.WorkspaceId && m.UserId == userId
                            join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                            select new { u.DisplayName, u.Email, m.Role }).SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return OperationResult<SharedPerson>.Fail(l["That person is not a member of this workspace."]);
        }

        if (userId == guide.OwnerId)
        {
            return OperationResult<SharedPerson>.Fail(l["{0} owns this guide.", target.DisplayName]);
        }

        if (target.Role >= WorkspaceRole.Admin)
        {
            return OperationResult<SharedPerson>.Fail(target.Role == WorkspaceRole.Owner
                ? l["{0} is a workspace owner and can already open and manage every guide.", target.DisplayName]
                : l["{0} is a workspace admin and can already open and manage every guide.", target.DisplayName]);
        }

        var max = GuidePermissions.MaxShare(target.Role);
        if (permission > max)
        {
            return OperationResult<SharedPerson>.Fail(target.Role == WorkspaceRole.Guest
                ? l["{0} is a Guest in this workspace, so they can only read guides.", target.DisplayName]
                : l["{0} is a Viewer in this workspace, so they can only read guides.", target.DisplayName]);
        }

        // One atomic statement, so two people sharing at once cannot collide on the key.
        var now = Now;
        var previousLevel = await UserGrants(guide.Id).Where(s => s.PrincipalId == userId).Select(s => (AccessLevel?)s.Level).SingleOrDefaultAsync(cancellationToken);
        var previous = previousLevel is { } level ? GuidePermissions.ToShare(level) : (SharePermission?)null;
        var granted = (int)GuidePermissions.ToLevel(permission);
        await db.InTransactionAsync(async ct =>
        {
            // USR-06: a share is a grant of View or Edit on the guide to one person (ADR 0025).
            var written = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                MERGE [Grants] WITH (HOLDLOCK) AS t
                USING (SELECT {(int)ItemType.Guide} AS [ItemType], {guide.Id} AS [ItemId], {(int)PrincipalType.User} AS [PrincipalType], {userId} AS [PrincipalId]) AS s
                ON t.[ItemType] = s.[ItemType] AND t.[ItemId] = s.[ItemId] AND t.[PrincipalType] = s.[PrincipalType] AND t.[PrincipalId] = s.[PrincipalId]
                WHEN MATCHED THEN UPDATE SET [Level] = {granted}
                WHEN NOT MATCHED THEN INSERT ([Id], [WorkspaceId], [ItemType], [ItemId], [PrincipalType], [PrincipalId], [Level], [CreatedByUserId], [CreatedUtc])
                    VALUES ({Guid.CreateVersion7()}, {guide.WorkspaceId}, {(int)ItemType.Guide}, {guide.Id}, {(int)PrincipalType.User}, {userId}, {granted}, {access.UserId}, {now});
                """,
                ct);
            if (previous != permission)
            {
                events.Raise(new ShareCreated(guide.Id, guide.Title, userId, permission.ToString(), previous?.ToString()) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });
            }

            return written;
        }, cancellationToken);
        logger.LogInformation("Guide {GuideId} shared with {UserId} ({Permission}) by {ActorId}", guide.Id, userId, permission, access.UserId);
        return OperationResult<SharedPerson>.Ok(new SharedPerson(userId, target.DisplayName, target.Email ?? string.Empty, target.Role, permission, max));
    }

    /// <summary>Stops sharing the guide with a member. Removing a share that does not exist is not an error.</summary>
    public async Task<OperationResult> UnshareAsync(GuideAccess access, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return OperationResult.Fail(l["Only the guide's owner and workspace admins can share it."]);
        }

        var removed = await db.InTransactionAsync(async ct =>
        {
            var count = await db.Grants.Where(s => s.ItemType == ItemType.Guide && s.ItemId == access.Guide.Id && s.PrincipalType == PrincipalType.User && s.PrincipalId == userId).ExecuteDeleteAsync(ct);
            if (count > 0)
            {
                events.Raise(new ShareRemoved(access.Guide.Id, access.Guide.Title, userId) { WorkspaceId = access.Guide.WorkspaceId, ActorUserId = access.UserId });
            }

            return count;
        }, cancellationToken);
        if (removed > 0)
        {
            logger.LogInformation("Guide {GuideId} no longer shared with {UserId}; changed by {ActorId}", access.Guide.Id, userId, access.UserId);
        }

        return OperationResult.Ok;
    }

    /// <summary>The item's active share link, or null if it has none.</summary>
    public async Task<ShareLinkView?> GetLinkAsync(IItemAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return null;
        }

        var row = await (from l in LinksOf(access.Item).AsNoTracking()
                         where l.RevokedUtc == null
                         join u in db.Users.AsNoTracking() on l.CreatedByUserId equals u.Id
                         select new { Link = l, u.DisplayName, AllowPublicLinks = db.Workspaces.Where(w => w.Id == access.WorkspaceId).Select(w => w.AllowPublicLinks).First() })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        // ADM-03 (ADR 0044): shown as who can open it now.
        row.Link.Access = GuidePermissions.Effective(row.Link.Access, row.AllowPublicLinks);
        return ToView(row.Link, row.DisplayName);
    }

    /// <summary>
    /// Creates the item's share link with <paramref name="settings"/> (the workspace default access when none is
    /// given), or changes the existing one: who can open it, its password (SHR-04) and its expiry (SHR-05).
    /// <c>Created</c> tells which happened.
    /// </summary>
    public async Task<OperationResult<(ShareLinkView Link, bool Created)>> SetLinkAsync(IItemAccess access, LinkSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(settings);
        if (!access.CanManage)
        {
            return OperationResult<(ShareLinkView, bool)>.Fail(CannotShare(access));
        }

        if (settings.Access is { } requested && !Enum.IsDefined(requested))
        {
            return OperationResult<(ShareLinkView, bool)>.Fail(l["Choose who can open the link: workspace members or anyone with the link."]);
        }

        if (Refusal(settings) is { } refusal)
        {
            return OperationResult<(ShareLinkView, bool)>.Fail(refusal);
        }

        var item = access.Item;
        var policy = await db.Workspaces.AsNoTracking().Where(w => w.Id == access.WorkspaceId)
            .Select(w => new { w.AllowPublicLinks, w.DefaultLinkAccess, w.RequirePublicLinkPassword, w.MaxLinkExpiryDays }).SingleAsync(cancellationToken);
        var rules = new LinkPolicy(policy.RequirePublicLinkPassword, policy.MaxLinkExpiryDays);
        if (settings.Access == LinkAccess.Anyone && !policy.AllowPublicLinks)
        {
            // ADM-03 (ADR 0044).
            return OperationResult<(ShareLinkView, bool)>.Fail(l["This workspace does not allow links for anyone. Choose workspace members."]);
        }

        for (var attempt = 0; ; attempt++)
        {
            var existing = await LinksOf(item).SingleOrDefaultAsync(l => l.RevokedUtc == null, cancellationToken);
            if (existing is not null)
            {
                var (refused, allowed) = ApplyPolicy(rules, policy.AllowPublicLinks, existing, settings.Access ?? existing.Access, settings);
                if (refused is not null)
                {
                    return OperationResult<(ShareLinkView, bool)>.Fail(refused);
                }

                settings = allowed;
                var changed = false;
                if (settings.Access is { } newAccess && newAccess != existing.Access)
                {
                    events.Raise(new ShareLinkChanged(GuideOf(item), access.Title, existing.Id, newAccess.ToString(), existing.Access.ToString(), PageOf(item)) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
                    existing.Access = newAccess;
                    changed = true;
                }

                changed |= Protect(existing, settings, access);
                changed |= SetEmbedSites(existing, settings, access);
                if (changed)
                {
                    await db.SaveChangesAsync(cancellationToken);
                    logger.LogInformation("Share link {LinkId} of {ItemType} {ItemId} changed by {ActorId}: {Access}, password {HasPassword}, expires {ExpiresUtc}", existing.Id, item.Type, item.Id, access.UserId, existing.Access, existing.PasswordHash is not null, existing.ExpiresUtc);
                }

                return OperationResult<(ShareLinkView, bool)>.Ok((ToView(existing, await CreatorNameAsync(existing, cancellationToken)), false));
            }

            var level = settings.Access ?? GuidePermissions.Effective(policy.DefaultLinkAccess, policy.AllowPublicLinks);
            var (policyRefusal, applied) = ApplyPolicy(rules, policy.AllowPublicLinks, existing: null, level, settings);
            if (policyRefusal is not null)
            {
                return OperationResult<(ShareLinkView, bool)>.Fail(policyRefusal);
            }

            settings = applied;
            var (token, hash) = SecretTokens.Create();
            var link = new ShareLink
            {
                GuideId = GuideOf(item),
                PageId = PageOf(item),
                TokenHash = hash,
                TokenProtected = Protector.Protect(token),
                Access = level,
                CreatedByUserId = access.UserId,
                CreatedUtc = Now,
            };
            db.ShareLinks.Add(link);
            events.Raise(new ShareLinkChanged(GuideOf(item), access.Title, link.Id, level.ToString(), PreviousAccess: null, PageOf(item)) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
            Protect(link, settings, access);
            SetEmbedSites(link, settings, access);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (attempt == 0 && ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                // Someone else created the item's link at the same moment (one active link per item): use theirs.
                db.ChangeTracker.Clear();
                continue;
            }

            logger.LogInformation("Share link {LinkId} ({Access}) created for {ItemType} {ItemId} by {ActorId}", link.Id, level, item.Type, item.Id, access.UserId);
            return OperationResult<(ShareLinkView, bool)>.Ok((ToView(link, await CreatorNameAsync(link, cancellationToken)), true));
        }
    }

    /// <summary>
    /// ADM-03 and SHR-05 (ADR 0075): the workspace's link rules, for a link being made (<paramref name="existing"/>
    /// null) or changed to <paramref name="access"/>. A link made or opened to anyone must then meet them: a password
    /// when the workspace asks for one (it cannot be removed either), and an expiry no later than the longest allowed,
    /// which is given to it when none was chosen. A link made before that only changes its expiry keeps the rest as it
    /// is. Answers why not, or the settings to apply.
    /// </summary>
    private (string? Refusal, LinkSettings Settings) ApplyPolicy(LinkPolicy rules, bool allowPublicLinks, ShareLink? existing, LinkAccess access, LinkSettings settings)
    {
        if (rules.IsNone)
        {
            return (null, settings);
        }

        var opening = existing is null || (access == LinkAccess.Anyone && existing.Access != LinkAccess.Anyone);
        var hasPassword = settings.Password is not null || (!settings.RemovePassword && existing?.PasswordHash is not null);
        if (rules.NeedsPassword(GuidePermissions.Effective(access, allowPublicLinks)) && !hasPassword && (opening || settings.RemovePassword))
        {
            return (opening
                ? l["This workspace asks for a password on links that anyone can open. Set a password for the link."]
                : l["This workspace asks for a password on links that anyone can open, so this one keeps its password."], settings);
        }

        if (rules.MaxExpiryDays is not { } days)
        {
            return (null, settings);
        }

        var latest = settings.EndOfDayAfter?.Invoke(Now, days) ?? Now.Date.AddDays(days + 1);
        if (settings.RemoveExpiry)
        {
            return (l["Links in this workspace stop working within {0} days, so this one needs a last day.", days], settings);
        }

        if (settings.ExpiresUtc is { } expires && Utc(expires) > latest)
        {
            return (l["Links in this workspace work for at most {0} days. Choose an earlier day.", days], settings);
        }

        return settings.ExpiresUtc is null && (existing is null || (opening && (existing.ExpiresUtc is null || existing.ExpiresUtc > latest)))
            ? (null, settings with { ExpiresUtc = latest })
            : (null, settings);
    }

    /// <summary>
    /// ADM-03 and SHR-05 (ADR 0075): the workspace's links that work now but do not meet its rules, because they were
    /// made before them: links anyone can open without a password, and links that work longer than allowed. Links of
    /// guides and (ADR 0074) of pages.
    /// </summary>
    public async Task<(int WithoutPassword, int TooLong)> CountLinksOutsidePolicyAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var workspace = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId)
            .Select(w => new { w.AllowPublicLinks, w.RequirePublicLinkPassword, w.MaxLinkExpiryDays }).SingleOrDefaultAsync(cancellationToken);
        if (workspace is null)
        {
            return (0, 0);
        }

        var now = Now;
        var links = db.ShareLinks.AsNoTracking()
            .Where(x => x.RevokedUtc == null && (x.ExpiresUtc == null || x.ExpiresUtc > now) && (db.Guides.Any(g => g.Id == x.GuideId && g.WorkspaceId == workspaceId) || db.Pages.Any(p => p.Id == x.PageId && p.WorkspaceId == workspaceId)));
        var withoutPassword = workspace.RequirePublicLinkPassword && workspace.AllowPublicLinks
            ? await links.CountAsync(x => x.Access == LinkAccess.Anyone && x.PasswordHash == null, cancellationToken)
            : 0;
        var latest = new LinkPolicy(false, workspace.MaxLinkExpiryDays).LatestExpiryUtc(now);
        var tooLong = latest is { } limit ? await links.CountAsync(x => x.ExpiresUtc == null || x.ExpiresUtc > limit, cancellationToken) : 0;
        return (withoutPassword, tooLong);
    }

    /// <summary>The links, active or not, of a guide or a page.</summary>
    private IQueryable<ShareLink> LinksOf(ItemRef item) => item.Type == ItemType.Page
        ? db.ShareLinks.Where(l => l.PageId == item.Id)
        : db.ShareLinks.Where(l => l.GuideId == item.Id);

    private static Guid? GuideOf(ItemRef item) => item.Type == ItemType.Guide ? item.Id : null;

    private static Guid? PageOf(ItemRef item) => item.Type == ItemType.Page ? item.Id : null;

    private string CannotShare(IItemAccess access) => access.Item.Type == ItemType.Page
        ? l["Only the page's owner and workspace admins can share it."]
        : l["Only the guide's owner and workspace admins can share it."];

    /// <summary>Why <paramref name="settings"/> cannot be applied to a link, or null.</summary>
    private string? Refusal(LinkSettings settings)
    {
        if (settings.Password is not null && settings.RemovePassword)
        {
            return l["Set a new password or remove it, not both."];
        }

        if (settings.Password is { } password && (password.Length < ShareLink.PasswordMinLength || password.Length > ShareLink.PasswordMaxLength || password.Any(char.IsControl)))
        {
            return l["A link's password has {0} to {1} characters.", ShareLink.PasswordMinLength, ShareLink.PasswordMaxLength];
        }

        if (settings.ExpiresUtc is not null && settings.RemoveExpiry)
        {
            return l["Set an expiry or remove it, not both."];
        }

        if (settings.ExpiresUtc is { } expires && (Utc(expires) <= Now || Utc(expires) > Now.AddYears(10)))
        {
            return l["Choose an expiry in the future, at most ten years away."];
        }

        if (settings.EmbedSites is { } sites)
        {
            if (ParseSites(sites) is not { } parsed)
            {
                return l["Write each site as its address, such as https://intranet.example.com, one per line."];
            }

            if (parsed.Count > EmbedSites.Max)
            {
                return l["List at most {0} sites.", EmbedSites.Max];
            }
        }

        return null;
    }

    private static IReadOnlyList<string>? ParseSites(IReadOnlyList<string> sites) =>
        sites.Any(s => string.IsNullOrWhiteSpace(s)) ? null : EmbedSites.Parse(string.Join('\n', sites));

    /// <summary>
    /// SHR-06 (ADR 0075): replaces the sites that may show the guide or (ADR 0074) the page through the link, in addition
    /// to the workspace's; audited when they changed.
    /// </summary>
    private bool SetEmbedSites(ShareLink link, LinkSettings settings, IItemAccess access)
    {
        if (settings.EmbedSites is not { } sites || ParseSites(sites) is not { } parsed)
        {
            return false;
        }

        var value = parsed.Count == 0 ? null : string.Join('\n', parsed);
        if (string.Equals(link.EmbedOrigins, value, StringComparison.Ordinal))
        {
            return false;
        }

        link.EmbedOrigins = value;
        events.Raise(new ShareLinkEmbedSitesChanged(link.GuideId, access.Title, link.Id, parsed.Count == 0 ? "none" : string.Join(' ', parsed), link.PageId)
        {
            WorkspaceId = access.WorkspaceId,
            ActorUserId = access.UserId,
        });
        return true;
    }

    /// <summary>
    /// SHR-04 and SHR-05: sets or removes the link's password (a new one gets a new stamp, so the old one stops opening
    /// it at once) and its expiry; audited when anything changed, never with the password.
    /// </summary>
    private bool Protect(ShareLink link, LinkSettings settings, IItemAccess access)
    {
        var password = "unchanged";
        if (settings.Password is { } value)
        {
            link.PasswordHash = Hasher.HashPassword(link, value);
            link.PasswordStamp = Guid.NewGuid();
            password = "set";
        }
        else if (settings.RemovePassword && link.PasswordHash is not null)
        {
            (link.PasswordHash, link.PasswordStamp) = (null, null);
            password = "removed";
        }

        var expiryChanged = false;
        if (settings.ExpiresUtc is { } expires && link.ExpiresUtc != Utc(expires))
        {
            link.ExpiresUtc = Utc(expires);
            expiryChanged = true;
        }
        else if (settings.RemoveExpiry && link.ExpiresUtc is not null)
        {
            link.ExpiresUtc = null;
            expiryChanged = true;
        }

        if (password == "unchanged" && !expiryChanged)
        {
            return false;
        }

        var expiry = link.ExpiresUtc is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture) : "never";
        events.Raise(new ShareLinkProtectionChanged(link.GuideId, access.Title, link.Id, password, expiry, link.PageId) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
        return true;
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    /// <summary>
    /// SHR-04: checks a link's password. Right, it answers the key the visitor's browser keeps to open the link (for as
    /// long as the password stays the same); wrong, it counts against the link and the client's address
    /// (<paramref name="client"/>, as the rate limits key it; see <see cref="ShareLinkPasswordAttempts"/>).
    /// </summary>
    public async Task<(UnlockOutcome Outcome, ShareLinkKey? Key)> UnlockAsync(string? token, Guid? userId, string? password, string client, CancellationToken cancellationToken)
    {
        var resolution = await ResolveAsync(token, userId, _ => false, cancellationToken);
        if (resolution.Status != ShareLinkStatus.PasswordRequired)
        {
            return (resolution.Status == ShareLinkStatus.Open ? UnlockOutcome.NotNeeded : UnlockOutcome.NotFound, null);
        }

        if (attempts.IsLockedOut(resolution.LinkId, client))
        {
            logger.LogWarning("Share link {LinkId}: a password was refused unchecked after too many wrong ones", resolution.LinkId);
            return (UnlockOutcome.TooManyAttempts, null);
        }

        var link = await db.ShareLinks.SingleAsync(x => x.Id == resolution.LinkId, cancellationToken);
        var verdict = string.IsNullOrEmpty(password) || link.PasswordHash is null || link.PasswordStamp is null
            ? PasswordVerificationResult.Failed
            : Hasher.VerifyHashedPassword(link, link.PasswordHash, password);
        if (verdict == PasswordVerificationResult.Failed)
        {
            attempts.Fail(link.Id, client);
            logger.LogWarning("Share link {LinkId}: wrong password", link.Id);
            return (UnlockOutcome.Wrong, null);
        }

        if (verdict == PasswordVerificationResult.SuccessRehashNeeded)
        {
            link.PasswordHash = Hasher.HashPassword(link, password!);
            await db.SaveChangesAsync(cancellationToken);
        }

        return (UnlockOutcome.Unlocked, new ShareLinkKey(link.Id, link.PasswordStamp!.Value));
    }

    /// <summary>
    /// SHR-11 (ADR 0060), for incident response: turns off every share link of the workspace's guides and (ADR 0074)
    /// pages at once, or only those anyone can open. For the workspace's Owners and Admins; audited once, with the
    /// count. Returns how many.
    /// </summary>
    public async Task<OperationResult<int>> RevokeAllLinksAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, bool anyoneOnly, CancellationToken cancellationToken)
    {
        if (role < WorkspaceRole.Admin)
        {
            return OperationResult<int>.Fail(l["Only workspace owners and admins can turn off every link."]);
        }

        var now = Now;
        var count = await db.InTransactionAsync(async ct =>
        {
            var links = db.ShareLinks.Where(x => x.RevokedUtc == null
                && (db.Guides.Any(g => g.Id == x.GuideId && g.WorkspaceId == workspaceId) || db.Pages.Any(p => p.Id == x.PageId && p.WorkspaceId == workspaceId)));
            if (anyoneOnly)
            {
                links = links.Where(x => x.Access == LinkAccess.Anyone);
            }

            var revoked = await links.ExecuteUpdateAsync(set => set.SetProperty(x => x.RevokedUtc, now), ct);
            events.Raise(new ShareLinksRevokedAll(revoked, anyoneOnly ? "anyone" : "all") { WorkspaceId = workspaceId, ActorUserId = actorId });
            return revoked;
        }, cancellationToken);
        logger.LogWarning("{Count} share links ({Scope}) of workspace {WorkspaceId} revoked at once by {ActorId}", count, anyoneOnly ? "anyone" : "all", workspaceId, actorId);
        return OperationResult<int>.Ok(count);
    }

    /// <summary>Revokes the item's share link: it stops working at once, images and files included. No link is not an error.</summary>
    public async Task<OperationResult> RevokeLinkAsync(IItemAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanManage)
        {
            return OperationResult.Fail(CannotShare(access));
        }

        var now = Now;
        var item = access.Item;
        var revoked = await db.InTransactionAsync(async ct =>
        {
            var active = LinksOf(item).Where(l => l.RevokedUtc == null);
            var linkId = await active.Select(l => (Guid?)l.Id).SingleOrDefaultAsync(ct);
            var count = await active.ExecuteUpdateAsync(s => s.SetProperty(l => l.RevokedUtc, now), ct);
            if (count > 0 && linkId is { } id)
            {
                events.Raise(new ShareLinkRevoked(GuideOf(item), access.Title, id, PageOf(item)) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
            }

            return count;
        }, cancellationToken);
        if (revoked > 0)
        {
            logger.LogInformation("Share link of {ItemType} {ItemId} revoked by {ActorId}", item.Type, item.Id, access.UserId);
        }

        return OperationResult.Ok;
    }

    /// <summary>
    /// What a link token gives a visitor, checked on every request so a revoke, an expiry, a deleted guide or page or a
    /// removed member takes effect at once. <paramref name="userId"/> is the signed-in visitor, if any; for a link with
    /// a password (SHR-04), <paramref name="isUnlocked"/> says whether the visitor gave the current one.
    /// </summary>
    public async Task<ShareLinkResolution> ResolveAsync(string? token, Guid? userId, Func<ShareLinkKey, bool>? isUnlocked, CancellationToken cancellationToken)
    {
        if (SecretTokens.TryHash(token) is not { } hash)
        {
            return ShareLinkResolution.NotFound;
        }

        var row = await (from l in db.ShareLinks.AsNoTracking()
                         where l.TokenHash == hash
                         join g in db.Guides.AsNoTracking() on l.GuideId equals (Guid?)g.Id into guides
                         from g in guides.DefaultIfEmpty()
                         join p in db.Pages.AsNoTracking() on l.PageId equals (Guid?)p.Id into pages
                         from p in pages.DefaultIfEmpty()
                         select new { l.Id, l.Access, l.RevokedUtc, l.ExpiresUtc, l.PasswordStamp, Guide = g, Page = p }).SingleOrDefaultAsync(cancellationToken);
        var deleted = row?.Guide is { } linked ? linked.DeletedUtc is not null : row?.Page is not { DeletedUtc: null };
        if (row is null || row.RevokedUtc is not null || deleted || row.ExpiresUtc <= Now)
        {
            // SHR-05: an expired link is as gone as a revoked one.
            return ShareLinkResolution.NotFound;
        }

        var workspaceId = row.Guide?.WorkspaceId ?? row.Page!.WorkspaceId;
        var type = row.Guide is null ? ItemType.Page : ItemType.Guide;
        var allowPublicLinks = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.AllowPublicLinks).SingleAsync(cancellationToken);

        // ADM-03 (ADR 0044): while the workspace does not allow links for anyone, such a link is for its members only.
        var access = GuidePermissions.Effective(row.Access, allowPublicLinks);
        WorkspaceRole? role = null;
        if (access == LinkAccess.Workspace)
        {
            if (userId is not { } visitor)
            {
                return new ShareLinkResolution(ShareLinkStatus.SignInRequired, row.Id, Access: access, WorkspaceId: workspaceId) { Type = type };
            }

            role = await db.WorkspaceMembers.AsNoTracking()
                .Where(m => m.WorkspaceId == workspaceId && m.UserId == visitor)
                .Select(m => (WorkspaceRole?)m.Role)
                .SingleOrDefaultAsync(cancellationToken);
        }

        if (GuidePermissions.ResolveLink(access, isActive: true, isDeleted: false, role) < AccessLevel.View)
        {
            return ShareLinkResolution.NotFound;
        }

        // SHR-04: the password is asked for after sign-in, of everyone, members included.
        return row.PasswordStamp is { } stamp && isUnlocked?.Invoke(new ShareLinkKey(row.Id, stamp)) != true
            ? new ShareLinkResolution(ShareLinkStatus.PasswordRequired, row.Id, Access: access, WorkspaceId: workspaceId) { Type = type }
            : new ShareLinkResolution(ShareLinkStatus.Open, row.Id, row.Guide, access, workspaceId) { Page = row.Page, Type = type };
    }

    /// <summary>The grants on a guide to individual people: what the share dialog lists as shares.</summary>
    private IQueryable<Grant> UserGrants(Guid guideId) =>
        db.Grants.AsNoTracking().Where(g => g.ItemType == ItemType.Guide && g.ItemId == guideId && g.PrincipalType == PrincipalType.User);

    private ShareLinkView ToView(ShareLink link, string createdBy)
    {
        Uri? url = null;
        Uri? embed = null;
        try
        {
            var token = Protector.Unprotect(link.TokenProtected);
            url = urls.Absolute(LinkPath(token));

            // SHR-06: only a link anyone can open without a password can be shown inside another site.
            embed = link.Access == LinkAccess.Anyone && link.PasswordHash is null ? urls.Absolute(EmbedPath(token)) : null;
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "The token of share link {LinkId} can no longer be decrypted; it can only be revoked", link.Id);
        }

        return new ShareLinkView(link.Id, url, link.Access, createdBy, link.CreatedUtc, link.PasswordHash is not null, link.ExpiresUtc, link.IsExpired(Now), embed, LinkSites(link.EmbedOrigins));
    }

    /// <summary>SHR-06 (ADR 0075): a link's own sites, as stored (one per line, already checked).</summary>
    public static IReadOnlyList<string> LinkSites(string? origins) =>
        string.IsNullOrEmpty(origins) ? [] : origins.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private Task<string> CreatorNameAsync(ShareLink link, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().Where(u => u.Id == link.CreatedByUserId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
}
