using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.Web.Accounts;

public enum ExternalSignInStatus
{
    SignedIn,

    /// <summary>The server has no accounts yet: continue on the setup page with the setup code.</summary>
    NeedsSetup,

    LockedOut,
    NotAllowed,
    Deactivated,

    /// <summary>SEC-20: a honey trap blocked the linked account.</summary>
    Blocked,

    /// <summary>No linked account or invitation applies.</summary>
    NoAccess,

    /// <summary>The provider did not return a subject.</summary>
    InvalidResponse,

    /// <summary>SEC-04: the provider's email address is not in one of its <c>AllowedEmailDomains</c>.</summary>
    DomainRefused,

    Failed,
}

public sealed record ExternalSignInResult(ExternalSignInStatus Status, string? Error = null);

/// <summary>A provider people can sign in with, for buttons and the profile page.</summary>
public sealed record ExternalProvider(string Id, string Scheme, string DisplayName);

/// <summary>
/// SEC-04 (ADR 0036): maps a sign-in with an OpenID Connect provider to a Nabu account, by the same rules as Microsoft
/// sign-in (SEC-16): accounts are found by the provider's issuer and subject only (<see cref="ExternalLoginKeys"/>);
/// a provider can be limited to email domains (<c>AllowedEmailDomains</c>); an identity with no account gets one only
/// through a pending invitation for its email address, which the provider must say it has verified, through joining
/// a workspace automatically when the provider allows it (<c>AutoProvisionUsers</c>), or the setup page when the server
/// has no accounts; it is never linked to an existing account because the addresses match (the owner of that account
/// links the provider from their profile while signed in).
/// </summary>
public sealed partial class ExternalAccountService(
    UserManager<NabuUser> users,
    NabuDbContext db,
    SignInManager<NabuUser> signIn,
    AccountService accounts,
    WorkspaceService workspaces,
    AccessBlockService blocks,
    IOptions<OpenIdConnectProvidersOptions> options,
    IOptions<LocalAccountOptions> local,
    IOptions<MicrosoftAuthenticationOptions> microsoft,
    IDomainEvents events,
    IStringLocalizer<SharedResource> l,
    ILogger<ExternalAccountService> logger)
{
    /// <summary>The providers switched on, in a stable order.</summary>
    public IReadOnlyList<ExternalProvider> Providers =>
        [.. options.Value.Enabled().Where(p => OpenIdConnectProvidersOptions.IsValidId(p.Id))
            .Select(p => new ExternalProvider(p.Id, OpenIdConnectProvidersOptions.SchemeFor(p.Id), p.Provider.DisplayName))];

    public ExternalProvider? Find(string? id) =>
        Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The identity in the external cookie, if it came from a provider that is switched on.</summary>
    public async Task<ExternalIdentity?> GetPendingIdentityAsync(string? expectedXsrf = null)
    {
        var info = await signIn.GetExternalLoginInfoAsync(expectedXsrf);
        return info is not null && Find(OpenIdConnectProvidersOptions.IdOf(info.LoginProvider)) is { } provider
            ? ExternalIdentity.TryRead(info, provider.DisplayName)
            : null;
    }

    public async Task<ExternalSignInResult> SignInAsync(ExternalProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var identity = await GetPendingIdentityAsync();
        if (identity is null || identity.ProviderId != provider.Id)
        {
            return new(ExternalSignInStatus.InvalidResponse);
        }

        // SEC-04: a provider limited to some email domains lets nobody else in, whatever account they have.
        var settings = options.Value.Find(identity.ProviderId);
        if (settings is not null && !settings.IsEmailAllowed(identity.Email, identity.EmailVerified))
        {
            LogDomainRefused(identity.ProviderId);
            await UpgradeLegacyLoginAsync(identity, cancellationToken);
            await RefusedAsync(identity, (await users.FindByLoginAsync(identity.Scheme, identity.ProviderKey))?.Id, cancellationToken);
            return new(ExternalSignInStatus.DomainRefused);
        }

        await UpgradeLegacyLoginAsync(identity, cancellationToken);

        // The provider brings its own second factor, as Microsoft does.
        var result = await signIn.ExternalLoginSignInAsync(identity.Scheme, identity.ProviderKey, isPersistent: false, bypassTwoFactor: true);
        if (result.Succeeded)
        {
            return new(ExternalSignInStatus.SignedIn);
        }

        if (result.IsLockedOut)
        {
            return new(ExternalSignInStatus.LockedOut);
        }

        if (result.IsNotAllowed)
        {
            var linked = await users.FindByLoginAsync(identity.Scheme, identity.ProviderKey);
            return new(linked?.DeactivatedUtc is not null ? ExternalSignInStatus.Deactivated
                : linked is not null && await blocks.IsUserBlockedAsync(linked.Id, cancellationToken) ? ExternalSignInStatus.Blocked
                : ExternalSignInStatus.NotAllowed);
        }

        return await ProvisionAsync(identity, cancellationToken);
    }

    /// <summary>Links the identity in the external cookie to the signed-in person.</summary>
    public async Task<OperationResult> LinkAsync(NabuUser user, ExternalProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(provider);

        // The XSRF value ties the external cookie to the account that started the link.
        var identity = await GetPendingIdentityAsync(user.Id.ToString());
        if (identity is null || identity.ProviderId != provider.Id)
        {
            return OperationResult.Fail(l["{0} didn't return the details Nabu needs. Try again.", provider.DisplayName]);
        }

        if (options.Value.Find(identity.ProviderId) is { } settings && !settings.IsEmailAllowed(identity.Email, identity.EmailVerified))
        {
            LogDomainRefused(identity.ProviderId);
            return OperationResult.Fail(l["This {0} account's email address isn't in a domain this server accepts for {0}.", provider.DisplayName]);
        }

        // A login made before v1.0 under the subject alone is the same login: it takes the new key first.
        await UpgradeLegacyLoginAsync(identity, cancellationToken);
        var owner = await users.FindByLoginAsync(identity.Scheme, identity.ProviderKey);
        if (owner is not null)
        {
            return owner.Id == user.Id ? OperationResult.Ok : OperationResult.Fail(l["This {0} account is already linked to another Nabu account.", provider.DisplayName]);
        }

        if ((await users.GetLoginsAsync(user)).Any(info => info.LoginProvider == identity.Scheme))
        {
            return OperationResult.Fail(l["Your account is already linked to a different {0} account. Unlink it first.", provider.DisplayName]);
        }

        var added = await users.AddLoginAsync(user, new UserLoginInfo(identity.Scheme, identity.ProviderKey, provider.DisplayName));
        if (!added.Succeeded)
        {
            return OperationResult.Fail(added.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.LoginAlreadyAssociated))
                ? l["This {0} account is already linked to another Nabu account.", provider.DisplayName]
                : l["The {0} account could not be linked. Try again.", provider.DisplayName]);
        }

        LogLinked(user.Id, provider.Id);
        await events.PublishAsync(new ExternalLoginLinked(user.Id, identity.Scheme) { ActorUserId = user.Id }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>The providers linked to <paramref name="user"/>, by ID.</summary>
    public async Task<IReadOnlySet<string>> LinkedAsync(NabuUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return (await users.GetLoginsAsync(user))
            .Select(info => OpenIdConnectProvidersOptions.IdOf(info.LoginProvider))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Removes the provider's login unless it is the only way left to sign in.</summary>
    public async Task<OperationResult> UnlinkAsync(NabuUser user, ExternalProvider provider)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(provider);
        var logins = await users.GetLoginsAsync(user);
        var login = logins.FirstOrDefault(info => info.LoginProvider == provider.Scheme);
        if (login is null)
        {
            return OperationResult.Ok;
        }

        // Another way in: a password (when allowed), Microsoft (when configured) or another provider that is on.
        var canUsePassword = local.Value.Enabled && await users.HasPasswordAsync(user);
        var otherLogins = logins.Where(info => info.LoginProvider != provider.Scheme
            && (info.LoginProvider == MicrosoftSignIn.Scheme ? MicrosoftSignIn.IsConfigured(microsoft.Value) : Find(OpenIdConnectProvidersOptions.IdOf(info.LoginProvider)) is not null));
        if (!canUsePassword && !otherLogins.Any())
        {
            return OperationResult.Fail(local.Value.Enabled
                ? l["Set a password before you unlink {0}, otherwise you won't be able to sign in.", provider.DisplayName]
                : l["{0} is your only way to sign in to this server, so it can't be unlinked.", provider.DisplayName]);
        }

        // Removing a login changes the security stamp, which signs out other sessions and extension tokens.
        var removed = await users.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
        if (!removed.Succeeded)
        {
            return OperationResult.Fail(l["The {0} account could not be unlinked. Try again.", provider.DisplayName]);
        }

        await signIn.RefreshSignInAsync(user);
        LogUnlinked(user.Id, provider.Id);
        await events.PublishAsync(new ExternalLoginUnlinked(user.Id, provider.Scheme) { ActorUserId = user.Id }, CancellationToken.None);
        return OperationResult.Ok;
    }

    private async Task<ExternalSignInResult> ProvisionAsync(ExternalIdentity identity, CancellationToken cancellationToken)
    {
        // The very first account of the installation needs the setup code (ADR 0003), so hand over to /Setup.
        if (!await accounts.AnyUsersAsync(cancellationToken))
        {
            return new(ExternalSignInStatus.NeedsSetup);
        }

        var provider = options.Value.Find(identity.ProviderId);
        if (identity.Email is null || (provider?.RequireVerifiedEmail != false && !identity.EmailVerified))
        {
            LogUnverified(identity.ProviderId);
            await RefusedAsync(identity, null, cancellationToken);
            return new(ExternalSignInStatus.NoAccess);
        }

        // Never take over an existing account because the email matches (account-takeover protection).
        if (await users.FindByEmailAsync(identity.Email) is { } existing)
        {
            LogNotLinked(identity.ProviderId);
            await RefusedAsync(identity, existing.Id, cancellationToken);
            return new(ExternalSignInStatus.NoAccess);
        }

        // 1. Pending invitations for the address; 2. SEC-04: joining the provider's workspace automatically, when it
        // allows that (only for its AllowedEmailDomains, checked before).
        var invitations = await workspaces.FindPendingInvitationIdsAsync(identity.Email, cancellationToken);
        Guid? joins = null;
        var role = WorkspaceRole.Viewer;
        if (invitations.Count == 0 && provider is { AutoProvisionUsers: true } && provider.TryGetDefaultRole(out role))
        {
            joins = await workspaces.FindWorkspaceForProviderAsync(provider.Workspace, cancellationToken);
            if (joins is null)
            {
                LogNoWorkspace(identity.ProviderId);
            }
        }

        if (invitations.Count == 0 && joins is null)
        {
            await RefusedAsync(identity, null, cancellationToken);
            return new(ExternalSignInStatus.NoAccess);
        }

        var created = await accounts.CreateExternalAccountAsync(identity, workspaceName: null, cancellationToken);
        if (!created.Succeeded)
        {
            return new(ExternalSignInStatus.Failed, created.Errors.Count > 0 ? created.Errors[0] : null);
        }

        foreach (var invitation in invitations)
        {
            await workspaces.AcceptInvitationAsync(invitation, created.User!, cancellationToken);
        }

        if (joins is { } workspaceId)
        {
            await workspaces.AddMemberAsync(workspaceId, created.User!.Id, role, cancellationToken, via: identity.Scheme);
            LogAutoProvisioned(created.User.Id, workspaceId, identity.ProviderId, role.ToString());
        }

        await signIn.SignInAsync(created.User!, isPersistent: false, identity.Scheme);
        return new(ExternalSignInStatus.SignedIn);
    }

    /// <summary>
    /// SEC-04 (ADR 0036, amended): a login made before v1.0 is keyed by the provider's subject alone. The first sign-in
    /// or link after the upgrade gives it the key with the issuer, in place, so its owner keeps their account and
    /// nothing else changes (no new security stamp, no session ended). A login that already has the new key is left.
    /// </summary>
    private async Task UpgradeLegacyLoginAsync(ExternalIdentity identity, CancellationToken cancellationToken)
    {
        if (identity.LegacyKey is not { } legacy)
        {
            return;
        }

        var scheme = identity.Scheme;
        var upgraded = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE [AspNetUserLogins] SET [ProviderKey] = {identity.ProviderKey}
            WHERE [LoginProvider] = {scheme} AND [ProviderKey] = {legacy}
                AND NOT EXISTS (SELECT 1 FROM [AspNetUserLogins] WITH (UPDLOCK, HOLDLOCK) WHERE [LoginProvider] = {scheme} AND [ProviderKey] = {identity.ProviderKey})
            """,
            cancellationToken);
        if (upgraded > 0)
        {
            LogLegacyLoginUpgraded(identity.ProviderId);
        }
    }

    /// <summary>
    /// ADM-04: an identity that may not sign in. <paramref name="userId"/> is the account whose address it matched, if
    /// any. The address the provider gave is recorded (ADR 0084), so that the people who run the server see whom it
    /// turned away even when it matches no account.
    /// </summary>
    private Task RefusedAsync(ExternalIdentity identity, Guid? userId, CancellationToken cancellationToken) =>
        events.PublishAsync(new UserSignInFailed(userId, identity.Scheme, UserSignInFailed.Refused, identity.Email), cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in with provider {Provider} refused: no email address, or one the provider has not verified")]
    private partial void LogUnverified(string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in with provider {Provider} matched an existing account by email; it was not linked")]
    private partial void LogNotLinked(string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in with provider {Provider} refused: the email address is not in its AllowedEmailDomains, or not verified")]
    private partial void LogDomainRefused(string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "A login of provider {Provider} made before v1.0 was given the key with the issuer")]
    private partial void LogLegacyLoginUpgraded(string provider);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Provider {Provider} has AutoProvisionUsers on, but its Workspace setting names no workspace (or is empty on a server with several): nobody joins automatically")]
    private partial void LogNoWorkspace(string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} joined workspace {WorkspaceId} automatically through provider {Provider} as {Role}")]
    private partial void LogAutoProvisioned(Guid userId, Guid workspaceId, string provider, string role);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} linked an account at provider {Provider}")]
    private partial void LogLinked(Guid userId, string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} unlinked its account at provider {Provider}")]
    private partial void LogUnlinked(Guid userId, string provider);
}
