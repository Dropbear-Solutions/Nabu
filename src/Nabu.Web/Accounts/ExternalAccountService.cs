using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Infrastructure.Configuration;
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

    /// <summary>No linked account or invitation applies.</summary>
    NoAccess,

    /// <summary>The provider did not return a subject.</summary>
    InvalidResponse,

    Failed,
}

public sealed record ExternalSignInResult(ExternalSignInStatus Status, string? Error = null);

/// <summary>A provider people can sign in with, for buttons and the profile page.</summary>
public sealed record ExternalProvider(string Id, string Scheme, string DisplayName);

/// <summary>
/// SEC-04 (ADR 0036): maps a sign-in with an OpenID Connect provider to a Nabu account, by the same rules as Microsoft
/// sign-in (SEC-16): accounts are found by the provider's subject only; an identity with no account gets one only
/// through a pending invitation for its email address, which the provider must say it has verified, or the setup page
/// when the server has no accounts; it is never linked to an existing account because the addresses match (the owner
/// of that account links the provider from their profile while signed in).
/// </summary>
public sealed partial class ExternalAccountService(
    UserManager<NabuUser> users,
    SignInManager<NabuUser> signIn,
    AccountService accounts,
    WorkspaceService workspaces,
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
            return new(linked?.DeactivatedUtc is not null ? ExternalSignInStatus.Deactivated : ExternalSignInStatus.NotAllowed);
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

        var provider = options.Value.Providers.GetValueOrDefault(identity.ProviderId);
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

        var invitations = await workspaces.FindPendingInvitationIdsAsync(identity.Email, cancellationToken);
        if (invitations.Count == 0)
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

        await signIn.SignInAsync(created.User!, isPersistent: false, identity.Scheme);
        return new(ExternalSignInStatus.SignedIn);
    }

    /// <summary>ADM-04: an identity that may not sign in. <paramref name="userId"/> is the account whose address it matched, if any.</summary>
    private Task RefusedAsync(ExternalIdentity identity, Guid? userId, CancellationToken cancellationToken) =>
        events.PublishAsync(new UserSignInFailed(userId, identity.Scheme, UserSignInFailed.Refused), cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in with provider {Provider} refused: no email address, or one the provider has not verified")]
    private partial void LogUnverified(string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in with provider {Provider} matched an existing account by email; it was not linked")]
    private partial void LogNotLinked(string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} linked an account at provider {Provider}")]
    private partial void LogLinked(Guid userId, string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} unlinked its account at provider {Provider}")]
    private partial void LogUnlinked(Guid userId, string provider);
}
