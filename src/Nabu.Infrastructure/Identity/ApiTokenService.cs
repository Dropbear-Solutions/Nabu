using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Identity;

/// <summary>SEC-08: whether a token still works.</summary>
public enum ApiTokenState
{
    Active,
    Expired,
    Revoked,
}

/// <summary>SEC-08: a person's access token, as their tokens page lists it. Never holds the token itself.</summary>
public sealed record PersonalTokenView(
    Guid Id,
    string Name,
    string Prefix,
    IReadOnlyList<string> Scopes,
    Guid? WorkspaceId,
    string? WorkspaceName,
    DateTime CreatedUtc,
    DateTime? ExpiresUtc,
    DateTime? LastUsedUtc,
    ApiTokenState State);

/// <summary>SEC-08: a workspace API key, as the workspace's keys page lists it. <see cref="Role"/> is its service account's.</summary>
public sealed record ApiKeyView(
    Guid Id,
    Guid ServiceAccountId,
    string Name,
    string Prefix,
    WorkspaceRole? Role,
    IReadOnlyList<string> Scopes,
    string? CreatedBy,
    DateTime CreatedUtc,
    DateTime? ExpiresUtc,
    DateTime? LastUsedUtc,
    ApiTokenState State);

/// <summary>A token or key just made. <see cref="Token"/> is shown once and never stored.</summary>
public sealed record CreatedApiToken(Guid Id, string Name, string Token);

/// <summary>What an API key command did; a refusal comes with a message saying why.</summary>
public enum ApiKeyOutcome
{
    Done,
    NotFound,
    Refused,
}

/// <summary>Who a valid token acts as and what it may do.</summary>
/// <param name="WorkspaceId">The one workspace the token acts in (always set for a key), or null for all of the person's.</param>
public sealed record ApiTokenIdentity(
    Guid TokenId,
    ApiTokenKind Kind,
    Guid UserId,
    Guid? WorkspaceId,
    IReadOnlyList<string> Scopes,
    string DisplayName,
    string Culture,
    string TimeZone);

/// <summary>
/// SEC-08 (ADR 0037): personal access tokens and workspace API keys. A personal token acts as its person, in all of
/// their workspaces or in one; a workspace key acts as its own service account, a member of one workspace with the
/// role chosen (Viewer or Editor), so the permission service, ownership and the audit log work for it as for anyone.
/// Only a hash of each token is stored; the token is shown once, when it is made. A token is refused when it is unknown,
/// revoked or expired, when its account is deactivated, and when it is limited to a workspace its account is no
/// longer an active member of.
/// </summary>
public sealed partial class ApiTokenService(NabuDbContext db, IDomainEvents events, TimeProvider time, IStringLocalizer l, ILogger<ApiTokenService> logger)
{
    /// <summary>The most personal tokens a person can have working at once.</summary>
    public const int MaxActivePersonalTokens = 20;

    /// <summary>The prefix of a service account's user name; it is never an email address, so nobody can sign in with it.</summary>
    public const string ServiceAccountUserNamePrefix = "nabu-api-key-";

    /// <summary>How long a token can be made to work, in days (a workspace key can also be made to never expire).</summary>
    public static readonly IReadOnlyList<int> Lifetimes = [30, 90, 180, 365];

    /// <summary>
    /// The roles a workspace key can have. SEC-08 (ADR 0037, amended): Admin too, so that the <c>workspace:admin</c> and
    /// <c>audit:read</c> scopes can work for a key; never Owner.
    /// </summary>
    public static readonly IReadOnlyList<WorkspaceRole> KeyRoles = [WorkspaceRole.Viewer, WorkspaceRole.Editor, WorkspaceRole.Admin];

    /// <summary><see cref="ApiToken.LastUsedUtc"/> is written at most this often for a token, not on every request.</summary>
    public static readonly TimeSpan LastUsedInterval = TimeSpan.FromMinutes(1);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The person's access tokens, newest first, working or not.</summary>
    public async Task<IReadOnlyList<PersonalTokenView>> ListPersonalAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = Now;
        var rows = await db.ApiTokens.AsNoTracking()
            .Where(t => t.UserId == userId && t.Kind == ApiTokenKind.Personal)
            .OrderByDescending(t => t.CreatedUtc)
            .Select(t => new
            {
                t.Id,
                t.Name,
                t.Prefix,
                t.Scopes,
                t.WorkspaceId,
                WorkspaceName = db.Workspaces.Where(w => w.Id == t.WorkspaceId).Select(w => w.Name).FirstOrDefault(),
                t.CreatedUtc,
                t.ExpiresUtc,
                t.LastUsedUtc,
                t.RevokedUtc,
            })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => new PersonalTokenView(
            r.Id, r.Name, r.Prefix, ApiScopes.Split(r.Scopes), r.WorkspaceId, r.WorkspaceName, r.CreatedUtc, r.ExpiresUtc, r.LastUsedUtc, StateOf(r.RevokedUtc, r.ExpiresUtc, now)))];
    }

    /// <summary>
    /// Makes a personal access token for <paramref name="userId"/> with <paramref name="scopes"/>, working for
    /// <paramref name="days"/> days, in every workspace of theirs or only in <paramref name="workspaceId"/>.
    /// </summary>
    public async Task<OperationResult<CreatedApiToken>> CreatePersonalAsync(
        Guid userId,
        string? name,
        IEnumerable<string?>? scopes,
        int days,
        Guid? workspaceId,
        CancellationToken cancellationToken)
    {
        if (Check(name, scopes, days) is { } invalid)
        {
            return OperationResult<CreatedApiToken>.Fail(invalid);
        }

        var account = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsServiceAccount, u.DeactivatedUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (account is null || account.IsServiceAccount || account.DeactivatedUtc is not null)
        {
            return OperationResult<CreatedApiToken>.Fail(l["This account cannot have access tokens."]);
        }

        if (workspaceId is { } limit && !await db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == limit && m.UserId == userId, cancellationToken))
        {
            return OperationResult<CreatedApiToken>.Fail(l["You are not a member of that workspace."]);
        }

        var now = Now;
        var expires = now.AddDays(days);
        var clean = CleanName(name)!;
        var chosen = ApiScopes.Join(ApiScopes.Normalize(scopes));
        var secret = ApiTokenSecret.Create(ApiTokenKind.Personal);
        var token = new ApiToken
        {
            Kind = ApiTokenKind.Personal,
            UserId = userId,
            WorkspaceId = workspaceId,
            Name = clean,
            Prefix = secret.Prefix,
            TokenHash = secret.Hash,
            Scopes = chosen,
            CreatedByUserId = userId,
            CreatedUtc = now,
            ExpiresUtc = expires,
        };
        var created = await db.InTransactionAsync(
            async ct =>
            {
                // The person's tokens stay locked until the transaction ends, so two requests at once cannot both pass the limit.
                if (await CountActivePersonalAsync(userId, now, ct) >= MaxActivePersonalTokens)
                {
                    return false;
                }

                db.ApiTokens.Add(token);
                events.Raise(new TokenCreated(token.Id, clean, chosen, Day(expires)) { WorkspaceId = workspaceId, ActorUserId = userId });
                return true;
            },
            cancellationToken);
        if (!created)
        {
            return OperationResult<CreatedApiToken>.Fail(l["You already have {0} working tokens, the most you can have. Revoke one you no longer use first.", MaxActivePersonalTokens]);
        }

        LogTokenCreated(token.Id, userId);
        return OperationResult<CreatedApiToken>.Ok(new CreatedApiToken(token.Id, clean, secret.Token));
    }

    /// <summary>Revokes one of the person's tokens: it stops working at once. False when they have no token with that ID.</summary>
    public async Task<bool> RevokePersonalAsync(Guid userId, Guid tokenId, CancellationToken cancellationToken)
    {
        var token = await db.ApiTokens.AsNoTracking()
            .Where(t => t.Id == tokenId && t.UserId == userId && t.Kind == ApiTokenKind.Personal)
            .Select(t => new { t.Name, t.WorkspaceId })
            .SingleOrDefaultAsync(cancellationToken);
        if (token is null)
        {
            return false;
        }

        var now = Now;
        await db.InTransactionAsync(
            async ct =>
            {
                var revoked = await db.ApiTokens.Where(t => t.Id == tokenId && t.RevokedUtc == null).ExecuteUpdateAsync(set => set.SetProperty(t => t.RevokedUtc, now), ct);
                if (revoked == 1)
                {
                    events.Raise(new TokenRevoked(tokenId, token.Name) { WorkspaceId = token.WorkspaceId, ActorUserId = userId });
                }

                return revoked;
            },
            cancellationToken);
        LogTokenRevoked(tokenId, userId);
        return true;
    }

    /// <summary>The workspace's API keys, newest first, working or not.</summary>
    public async Task<IReadOnlyList<ApiKeyView>> ListKeysAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var now = Now;
        var rows = await db.ApiTokens.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId && t.Kind == ApiTokenKind.WorkspaceKey)
            .OrderByDescending(t => t.CreatedUtc)
            .Select(t => new
            {
                t.Id,
                t.UserId,
                t.Name,
                t.Prefix,
                t.Scopes,
                Role = db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId && m.UserId == t.UserId).Select(m => (WorkspaceRole?)m.Role).FirstOrDefault(),
                CreatedBy = db.Users.Where(u => u.Id == t.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                t.CreatedUtc,
                t.ExpiresUtc,
                t.LastUsedUtc,
                t.RevokedUtc,
            })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => new ApiKeyView(
            r.Id, r.UserId, r.Name, r.Prefix, r.Role, ApiScopes.Split(r.Scopes), r.CreatedBy, r.CreatedUtc, r.ExpiresUtc, r.LastUsedUtc, StateOf(r.RevokedUtc, r.ExpiresUtc, now)))];
    }

    /// <summary>
    /// Makes a workspace API key with its own service account: a user that is not a person (no email, password or
    /// login, never able to sign in), named after the key, and a member of the workspace with <paramref name="role"/>.
    /// <paramref name="days"/> null makes a key that never expires. Owners and admins only.
    /// </summary>
    public async Task<(ApiKeyOutcome Outcome, string? Error, CreatedApiToken? Key)> CreateKeyAsync(
        Guid workspaceId,
        Guid actorId,
        string? name,
        WorkspaceRole role,
        IEnumerable<string?>? scopes,
        int? days,
        CancellationToken cancellationToken)
    {
        var actorRole = await db.WorkspaceMembers.AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId && m.UserId == actorId && m.DeactivatedUtc == null)
            .Select(m => (WorkspaceRole?)m.Role)
            .SingleOrDefaultAsync(cancellationToken);
        if (actorRole is not >= WorkspaceRole.Admin)
        {
            return (ApiKeyOutcome.Refused, l["Only owners and admins can manage API keys."], null);
        }

        if (Check(name, scopes, days ?? Lifetimes[0]) is { } invalid)
        {
            return (ApiKeyOutcome.Refused, invalid, null);
        }

        // SEC-08: never an Owner, and never more than the person making it.
        if (!KeyRoles.Contains(role) || role > actorRole)
        {
            return (ApiKeyOutcome.Refused, l["An API key is a Viewer, an Editor or an Admin of the workspace."], null);
        }

        var creator = await db.Users.AsNoTracking().Where(u => u.Id == actorId).Select(u => new { u.Culture, u.TimeZone }).SingleAsync(cancellationToken);
        var now = Now;
        var clean = CleanName(name)!;
        var chosen = ApiScopes.Join(ApiScopes.Normalize(scopes));
        var account = new NabuUser
        {
            DisplayName = clean,
            Culture = creator.Culture,
            TimeZone = creator.TimeZone,
            CreatedUtc = now,
            IsServiceAccount = true,
            EmailConfirmed = false,
            LockoutEnabled = false,
        };
        account.UserName = ServiceAccountUserNamePrefix + account.Id.ToString("N");
        account.NormalizedUserName = account.UserName.ToUpperInvariant();
        var secret = ApiTokenSecret.Create(ApiTokenKind.WorkspaceKey);
        var key = new ApiToken
        {
            Kind = ApiTokenKind.WorkspaceKey,
            UserId = account.Id,
            WorkspaceId = workspaceId,
            Name = clean,
            Prefix = secret.Prefix,
            TokenHash = secret.Hash,
            Scopes = chosen,
            CreatedByUserId = actorId,
            CreatedUtc = now,
            ExpiresUtc = days is { } lifetime ? now.AddDays(lifetime) : null,
        };
        await db.InTransactionAsync(
            ct =>
            {
                db.Users.Add(account);
                db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = workspaceId, UserId = account.Id, Role = role, JoinedUtc = now });
                db.ApiTokens.Add(key);
                events.Raise(new ApiKeyCreated(key.Id, clean, account.Id, role.ToString(), chosen, key.ExpiresUtc is { } expires ? Day(expires) : ApiKeyCreated.NeverExpires)
                {
                    WorkspaceId = workspaceId,
                    ActorUserId = actorId,
                });
                return Task.FromResult(true);
            },
            cancellationToken);
        LogKeyCreated(key.Id, workspaceId, account.Id, role, actorId);
        return (ApiKeyOutcome.Done, null, new CreatedApiToken(key.Id, clean, secret.Token));
    }

    /// <summary>Revokes a key of the workspace: it stops working at once. Its service account and access stay until it is deleted.</summary>
    public async Task<(ApiKeyOutcome Outcome, string? Error)> RevokeKeyAsync(Guid workspaceId, Guid actorId, Guid keyId, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(workspaceId, actorId, cancellationToken))
        {
            return (ApiKeyOutcome.Refused, l["Only owners and admins can manage API keys."]);
        }

        var key = await FindKeyAsync(workspaceId, keyId, cancellationToken);
        if (key is null)
        {
            return (ApiKeyOutcome.NotFound, null);
        }

        var now = Now;
        await db.InTransactionAsync(
            async ct =>
            {
                var revoked = await db.ApiTokens.Where(t => t.Id == keyId && t.RevokedUtc == null).ExecuteUpdateAsync(set => set.SetProperty(t => t.RevokedUtc, now), ct);
                if (revoked == 1)
                {
                    events.Raise(new ApiKeyRevoked(keyId, key.Name) { WorkspaceId = workspaceId, ActorUserId = actorId });
                }

                return revoked;
            },
            cancellationToken);
        LogKeyRevoked(keyId, workspaceId, actorId);
        return (ApiKeyOutcome.Done, null);
    }

    /// <summary>
    /// Deletes a key of the workspace with its service account's membership and the access it was given (grants and
    /// teams). The service account itself stays, without any membership, so what the key made keeps an owner and its
    /// history; owners and admins manage those guides, as they do a removed member's.
    /// </summary>
    public async Task<(ApiKeyOutcome Outcome, string? Error)> DeleteKeyAsync(Guid workspaceId, Guid actorId, Guid keyId, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(workspaceId, actorId, cancellationToken))
        {
            return (ApiKeyOutcome.Refused, l["Only owners and admins can manage API keys."]);
        }

        var key = await FindKeyAsync(workspaceId, keyId, cancellationToken);
        if (key is null)
        {
            return (ApiKeyOutcome.NotFound, null);
        }

        await db.InTransactionAsync(
            async ct =>
            {
                await db.Grants
                    .Where(g => g.WorkspaceId == workspaceId && g.PrincipalType == PrincipalType.User && g.PrincipalId == key.UserId)
                    .ExecuteDeleteAsync(ct);
                await db.TeamMembers
                    .Where(m => m.UserId == key.UserId && db.Teams.Any(t => t.Id == m.TeamId && t.WorkspaceId == workspaceId))
                    .ExecuteDeleteAsync(ct);
                await db.WorkspaceMembers.IncludingDeactivated()
                    .Where(m => m.WorkspaceId == workspaceId && m.UserId == key.UserId)
                    .ExecuteDeleteAsync(ct);
                var deleted = await db.ApiTokens.Where(t => t.Id == keyId).ExecuteDeleteAsync(ct);
                events.Raise(new ApiKeyDeleted(keyId, key.Name, key.UserId) { WorkspaceId = workspaceId, ActorUserId = actorId });
                return deleted;
            },
            cancellationToken);
        LogKeyDeleted(keyId, workspaceId, key.UserId, actorId);
        return (ApiKeyOutcome.Done, null);
    }

    /// <summary>
    /// Who <paramref name="token"/> acts as, or null when it is refused: malformed, unknown, revoked or expired, its
    /// account deactivated, or limited to a workspace (a key always is) its account is not an active member of. The
    /// time it was last used is written at most every <see cref="LastUsedInterval"/>. The token is never logged.
    /// </summary>
    public async Task<ApiTokenIdentity?> AuthenticateAsync(string? token, CancellationToken cancellationToken)
    {
        if (ApiTokenSecret.TryParse(token) is not { } parsed)
        {
            LogRefused(null, "malformed");
            return null;
        }

        var now = Now;
        var row = await (from t in db.ApiTokens.AsNoTracking()
                         join u in db.Users.AsNoTracking() on t.UserId equals u.Id
                         where t.TokenHash == parsed.Hash
                         select new
                         {
                             t.Id,
                             t.Kind,
                             t.UserId,
                             t.WorkspaceId,
                             t.Scopes,
                             t.ExpiresUtc,
                             t.RevokedUtc,
                             t.LastUsedUtc,
                             u.DisplayName,
                             u.Culture,
                             u.TimeZone,
                             u.IsServiceAccount,
                             u.DeactivatedUtc,

                             // Active memberships only (the ActiveMembers filter).
                             Member = t.WorkspaceId == null || db.WorkspaceMembers.Any(m => m.WorkspaceId == t.WorkspaceId && m.UserId == t.UserId),
                         })
            .SingleOrDefaultAsync(cancellationToken);
        var refusal = row is null || row.Kind != parsed.Kind ? "unknown"
            : row.RevokedUtc is not null ? "revoked"
            : row.ExpiresUtc <= now ? "expired"
            : row.DeactivatedUtc is not null ? "account deactivated"
            : row.IsServiceAccount != (row.Kind == ApiTokenKind.WorkspaceKey) || (row.Kind == ApiTokenKind.WorkspaceKey && row.WorkspaceId is null) ? "not its kind of account"
            : !row.Member ? "no active membership of its workspace"
            : null;
        if (refusal is not null)
        {
            LogRefused(row?.Id, refusal);
            return null;
        }

        if (row!.LastUsedUtc is not { } lastUsed || now - lastUsed >= LastUsedInterval)
        {
            // Several requests at once write it once at most.
            var due = now - LastUsedInterval;
            await db.ApiTokens.Where(t => t.Id == row.Id && (t.LastUsedUtc == null || t.LastUsedUtc <= due))
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.LastUsedUtc, now), cancellationToken);
        }

        return new ApiTokenIdentity(row.Id, row.Kind, row.UserId, row.WorkspaceId, ApiScopes.Split(row.Scopes), row.DisplayName, row.Culture, row.TimeZone);
    }

    /// <summary>
    /// USR-03, USR-08 (ADR 0035 and 0037): revokes the person's personal tokens limited to <paramref name="workspaceId"/>
    /// (they left it or were deactivated in it), or all of them (their account was deactivated), in the caller's
    /// transaction. They would be refused anyway; revoked, they show as such and never work again, even if the person
    /// comes back. Returns how many.
    /// </summary>
    internal static Task<int> RevokePersonalTokensAsync(NabuDbContext db, Guid userId, Guid? workspaceId, DateTime now, CancellationToken cancellationToken)
    {
        var tokens = db.ApiTokens.Where(t => t.UserId == userId && t.Kind == ApiTokenKind.Personal && t.RevokedUtc == null);
        if (workspaceId is { } limit)
        {
            tokens = tokens.Where(t => t.WorkspaceId == limit);
        }

        return tokens.ExecuteUpdateAsync(set => set.SetProperty(t => t.RevokedUtc, now), cancellationToken);
    }

    /// <summary>A token's name: single spaces, at most <see cref="ApiToken.NameMaxLength"/> characters; null when empty or too long.</summary>
    public static string? CleanName(string? name)
    {
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length is 0 or > ApiToken.NameMaxLength ? null : clean;
    }

    private static ApiTokenState StateOf(DateTime? revokedUtc, DateTime? expiresUtc, DateTime now) =>
        revokedUtc is not null ? ApiTokenState.Revoked : expiresUtc <= now ? ApiTokenState.Expired : ApiTokenState.Active;

    private static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private string? Check(string? name, IEnumerable<string?>? scopes, int days)
    {
        if (CleanName(name) is null)
        {
            return l["Enter a name of up to {0} characters.", ApiToken.NameMaxLength];
        }

        if (ApiScopes.Normalize(scopes).Count == 0)
        {
            return l["Choose at least one scope."];
        }

        return Lifetimes.Contains(days) ? null : l["Choose when it expires."].Value;
    }

    private Task<int> CountActivePersonalAsync(Guid userId, DateTime now, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS [Value] FROM [ApiTokens] WITH (UPDLOCK, HOLDLOCK) WHERE [UserId] = {userId} AND [Kind] = {(int)ApiTokenKind.Personal} AND [RevokedUtc] IS NULL AND ([ExpiresUtc] IS NULL OR [ExpiresUtc] > {now})")
            .SingleAsync(cancellationToken);

    private Task<bool> IsAdminAsync(Guid workspaceId, Guid actorId, CancellationToken cancellationToken) =>
        db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == workspaceId && m.UserId == actorId && m.Role >= WorkspaceRole.Admin, cancellationToken);

    private Task<ApiToken?> FindKeyAsync(Guid workspaceId, Guid keyId, CancellationToken cancellationToken) =>
        db.ApiTokens.AsNoTracking().SingleOrDefaultAsync(t => t.Id == keyId && t.WorkspaceId == workspaceId && t.Kind == ApiTokenKind.WorkspaceKey, cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Personal access token {TokenId} created by user {UserId}")]
    private partial void LogTokenCreated(Guid tokenId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Personal access token {TokenId} revoked by user {UserId}")]
    private partial void LogTokenRevoked(Guid tokenId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "API key {KeyId} created in workspace {WorkspaceId} for service account {ServiceAccountId} with role {Role} by {ActorId}")]
    private partial void LogKeyCreated(Guid keyId, Guid workspaceId, Guid serviceAccountId, WorkspaceRole role, Guid actorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "API key {KeyId} of workspace {WorkspaceId} revoked by {ActorId}")]
    private partial void LogKeyRevoked(Guid keyId, Guid workspaceId, Guid actorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "API key {KeyId} of workspace {WorkspaceId} deleted with service account {ServiceAccountId}'s membership by {ActorId}")]
    private partial void LogKeyDeleted(Guid keyId, Guid workspaceId, Guid serviceAccountId, Guid actorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "API token {TokenId} refused: {Reason}")]
    private partial void LogRefused(Guid? tokenId, string reason);
}
