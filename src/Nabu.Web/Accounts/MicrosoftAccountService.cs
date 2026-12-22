using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.Web.Accounts;

public enum MicrosoftSignInStatus
{
    /// <summary>Signed in to an existing or newly provisioned account.</summary>
    SignedIn,

    /// <summary>The server has no accounts yet: continue on the setup page with the setup code.</summary>
    NeedsSetup,

    LockedOut,
    NotAllowed,

    /// <summary>The tenant is not in <c>AllowedTenantIds</c>.</summary>
    TenantRefused,

    /// <summary>No linked account, invitation or automatic joining applies: ask an administrator.</summary>
    NoAccess,

    /// <summary>Microsoft did not return the tenant and object IDs.</summary>
    InvalidResponse,

    Failed,

    /// <summary>USR-08: the linked account is deactivated.</summary>
    Deactivated,

    /// <summary>SEC-20: a honey trap blocked the linked account.</summary>
    Blocked,
}

public sealed record MicrosoftSignInResult(MicrosoftSignInStatus Status, string? Error = null);

/// <summary>
/// SEC-16: maps a Microsoft sign-in to a Nabu account. Accounts are found by the login key <c>{tid}:{oid}</c> only.
/// A Microsoft identity with no linked account gets one only through, in order: a pending invitation for its email
/// address, automatic joining of the workspace bound to its tenant, or the setup page when the server has no accounts.
/// It is never linked to an existing account because the email addresses match; the owner of that account links
/// Microsoft from their profile while signed in.
/// </summary>
public sealed partial class MicrosoftAccountService(
    UserManager<NabuUser> users,
    SignInManager<NabuUser> signIn,
    AccountService accounts,
    WorkspaceService workspaces,
    AccessBlockService blocks,
    IOptions<MicrosoftAuthenticationOptions> microsoft,
    IOptions<LocalAccountOptions> local,
    IDomainEvents events,
    IStringLocalizer<SharedResource> l,
    ILogger<MicrosoftAccountService> logger)
{
    public bool IsConfigured => MicrosoftSignIn.IsConfigured(microsoft.Value);

    /// <summary>Reads the Microsoft identity from the external cookie, or null if there is none.</summary>
    public async Task<MicrosoftIdentity?> GetPendingIdentityAsync(string? expectedXsrf = null)
    {
        var info = await signIn.GetExternalLoginInfoAsync(expectedXsrf);
        return info is not null && info.LoginProvider == MicrosoftSignIn.Scheme ? MicrosoftIdentity.TryRead(info.Principal) : null;
    }

    public bool IsTenantAllowed(MicrosoftIdentity identity) => identity is not null && microsoft.Value.IsTenantAllowed(identity.TenantId);

    public async Task<MicrosoftSignInResult> SignInAsync(CancellationToken cancellationToken)
    {
        var identity = await GetPendingIdentityAsync();
        if (identity is null)
        {
            return new(MicrosoftSignInStatus.InvalidResponse);
        }

        if (!IsTenantAllowed(identity))
        {
            LogTenantRefused(identity.TenantId);
            await RefusedAsync(identity, null, cancellationToken);
            return new(MicrosoftSignInStatus.TenantRefused);
        }

        var result = await signIn.ExternalLoginSignInAsync(MicrosoftSignIn.Scheme, identity.ProviderKey, isPersistent: false, bypassTwoFactor: true);
        if (result.Succeeded)
        {
            return new(MicrosoftSignInStatus.SignedIn);
        }

        if (result.IsLockedOut)
        {
            return new(MicrosoftSignInStatus.LockedOut);
        }

        if (result.IsNotAllowed)
        {
            // USR-08 (ADR 0035): Microsoft has just proved who this is, so they may learn that their account is deactivated.
            var linked = await users.FindByLoginAsync(MicrosoftSignIn.Scheme, identity.ProviderKey);
            return new(linked?.DeactivatedUtc is not null ? MicrosoftSignInStatus.Deactivated
                : linked is not null && await blocks.IsUserBlockedAsync(linked.Id, cancellationToken) ? MicrosoftSignInStatus.Blocked
                : MicrosoftSignInStatus.NotAllowed);
        }

        return await ProvisionAsync(identity, cancellationToken);
    }

    /// <summary>Links the Microsoft identity in the external cookie to the signed-in user.</summary>
    public async Task<OperationResult> LinkAsync(NabuUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        // The XSRF value ties the external cookie to the account that started the link.
        var identity = await GetPendingIdentityAsync(user.Id.ToString());
        if (identity is null)
        {
            return OperationResult.Fail(l["Microsoft didn't return the details Nabu needs. Try again."]);
        }

        if (!IsTenantAllowed(identity))
        {
            LogTenantRefused(identity.TenantId);
            return OperationResult.Fail(l["Your Microsoft organisation isn't allowed to sign in to this Nabu server."]);
        }

        var owner = await users.FindByLoginAsync(MicrosoftSignIn.Scheme, identity.ProviderKey);
        if (owner is not null)
        {
            return owner.Id == user.Id ? OperationResult.Ok : OperationResult.Fail(l["This Microsoft account is already linked to another Nabu account."]);
        }

        if ((await users.GetLoginsAsync(user)).Any(info => info.LoginProvider == MicrosoftSignIn.Scheme))
        {
            return OperationResult.Fail(l["Your account is already linked to a different Microsoft account. Unlink it first."]);
        }

        var added = await users.AddLoginAsync(user, new UserLoginInfo(MicrosoftSignIn.Scheme, identity.ProviderKey, MicrosoftSignIn.DisplayName));
        if (!added.Succeeded)
        {
            return OperationResult.Fail(added.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.LoginAlreadyAssociated))
                ? l["This Microsoft account is already linked to another Nabu account."]
                : l["The Microsoft account could not be linked. Try again."]);
        }

        LogLinked(user.Id, identity.TenantId);
        await events.PublishAsync(new ExternalLoginLinked(user.Id, SignInMethods.Microsoft) { ActorUserId = user.Id }, cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>The tenant of the Microsoft account linked to <paramref name="user"/>, or null if none is linked.</summary>
    public async Task<string?> GetLinkedTenantAsync(NabuUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var login = (await users.GetLoginsAsync(user)).FirstOrDefault(info => info.LoginProvider == MicrosoftSignIn.Scheme);
        return login is null ? null : EntraTenants.Normalize(login.ProviderKey.Split(':')[0]);
    }

    /// <summary>Whether this server lets people from <paramref name="tenantId"/> sign in at all.</summary>
    public bool IsTenantAllowed(string tenantId) => microsoft.Value.IsTenantAllowed(tenantId);

    /// <summary>Removes the Microsoft login unless it is the only way left to sign in.</summary>
    public async Task<OperationResult> UnlinkAsync(NabuUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var logins = await users.GetLoginsAsync(user);
        var login = logins.FirstOrDefault(info => info.LoginProvider == MicrosoftSignIn.Scheme);
        if (login is null)
        {
            return OperationResult.Ok;
        }

        var canUsePassword = local.Value.Enabled && await users.HasPasswordAsync(user);
        if (!canUsePassword && !logins.Any(info => info.LoginProvider != MicrosoftSignIn.Scheme))
        {
            return OperationResult.Fail(local.Value.Enabled
                ? l["Set a password before you unlink Microsoft, otherwise you won't be able to sign in."]
                : l["Microsoft is the only way to sign in to this server, so it can't be unlinked."]);
        }

        // Removing a login changes the security stamp, which signs out other sessions and extension tokens.
        var removed = await users.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
        if (!removed.Succeeded)
        {
            return OperationResult.Fail(l["The Microsoft account could not be unlinked. Try again."]);
        }

        await signIn.RefreshSignInAsync(user);
        LogUnlinked(user.Id);
        await events.PublishAsync(new ExternalLoginUnlinked(user.Id, SignInMethods.Microsoft) { ActorUserId = user.Id }, CancellationToken.None);
        return OperationResult.Ok;
    }

    private async Task<MicrosoftSignInResult> ProvisionAsync(MicrosoftIdentity identity, CancellationToken cancellationToken)
    {
        // 3. The very first account of the installation needs the setup code (ADR 0003), so hand over to /Setup.
        if (!await accounts.AnyUsersAsync(cancellationToken))
        {
            return new(MicrosoftSignInStatus.NeedsSetup);
        }

        // Without an email address there is nothing to match an invitation against.
        if (identity.Email is null)
        {
            await RefusedAsync(identity, null, cancellationToken);
            return new(MicrosoftSignInStatus.NoAccess);
        }

        // Never take over an existing account because the email matches (account-takeover protection).
        if (await users.FindByEmailAsync(identity.Email) is { } existing)
        {
            LogNotLinked(identity.TenantId);
            await RefusedAsync(identity, existing.Id, cancellationToken);
            return new(MicrosoftSignInStatus.NoAccess);
        }

        // 1. Pending invitations for the address; 2. automatic joining of the workspace bound to the tenant.
        var invitations = await workspaces.FindPendingInvitationIdsAsync(identity.Email, cancellationToken);
        Guid? tenantWorkspace = null;
        if (invitations.Count == 0 && microsoft.Value.AutoProvisionUsers)
        {
            tenantWorkspace = await workspaces.FindWorkspaceForTenantAsync(identity.TenantId, cancellationToken);
        }

        if (invitations.Count == 0 && tenantWorkspace is null)
        {
            await RefusedAsync(identity, null, cancellationToken);
            return new(MicrosoftSignInStatus.NoAccess);
        }

        var created = await accounts.CreateMicrosoftAccountAsync(identity, workspaceName: null, entraTenantId: null, cancellationToken);
        if (!created.Succeeded)
        {
            return new(MicrosoftSignInStatus.Failed, created.Errors.Count > 0 ? created.Errors[0] : null);
        }

        var user = created.User!;
        foreach (var invitation in invitations)
        {
            await workspaces.AcceptInvitationAsync(invitation, user, cancellationToken);
        }

        if (tenantWorkspace is { } workspaceId && microsoft.Value.TryGetDefaultRole(out var role))
        {
            await workspaces.AddMemberAsync(workspaceId, user.Id, role, cancellationToken);
            LogAutoProvisioned(user.Id, workspaceId, role.ToString());
        }

        await signIn.SignInAsync(user, isPersistent: false, MicrosoftSignIn.Scheme);
        return new(MicrosoftSignInStatus.SignedIn);
    }

    /// <summary>
    /// ADM-04: a Microsoft identity that may not sign in. <paramref name="userId"/> is the account whose address it
    /// matched, if any. The address Microsoft gave is recorded (ADR 0084), so that the people who run the server see
    /// whom it turned away even when it matches no account.
    /// </summary>
    private Task RefusedAsync(MicrosoftIdentity identity, Guid? userId, CancellationToken cancellationToken) =>
        events.PublishAsync(new UserSignInFailed(userId, SignInMethods.Microsoft, UserSignInFailed.Refused, identity.Email), cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in refused: tenant {TenantId} is not in Authentication:Microsoft:AllowedTenantIds")]
    private partial void LogTenantRefused(string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Microsoft sign-in from tenant {TenantId} matched an existing account by email; it was not linked")]
    private partial void LogNotLinked(string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} joined workspace {WorkspaceId} automatically as {Role}")]
    private partial void LogAutoProvisioned(Guid userId, Guid workspaceId, string role);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} linked a Microsoft account from tenant {TenantId}")]
    private partial void LogLinked(Guid userId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} unlinked its Microsoft account")]
    private partial void LogUnlinked(Guid userId);
}
