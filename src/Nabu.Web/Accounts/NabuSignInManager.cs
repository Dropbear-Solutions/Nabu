using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// ADM-04: Identity's sign-in manager, recording every sign-in, failed sign-in and sign-out as a domain event
/// (ADR 0022). Password, Microsoft, first-account, invitation and registration sign-ins all pass through here, so no
/// page has to remember to record them. Refreshing the cookie after a profile change is not a sign-in and is not
/// recorded. A failed attempt for an unknown address is recorded by the sign-in page, without the address.
/// </summary>
internal sealed class NabuSignInManager(
    UserManager<NabuUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<NabuUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<NabuUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<NabuUser> confirmation,
    AccessBlockService blocks,
    IDomainEvents events,
    TimeProvider time)
    : SignInManager<NabuUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    private readonly IAuthenticationSchemeProvider _schemes = schemes;

    private bool _refreshing;

    /// <summary>
    /// USR-08 (ADR 0035): a deactivated account cannot sign in by any means. Password and Microsoft sign-in, and the
    /// extension's authorization and token endpoints, all ask here. SEC-08 (ADR 0037): nor can an API key's service
    /// account, ever; only its key acts as it. SEC-20 (ADR 0091): nor one that a honey trap blocked.
    /// </summary>
    public override async Task<bool> CanSignInAsync(NabuUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.DeactivatedUtc is null && !user.IsServiceAccount && !await blocks.IsUserBlockedAsync(user.Id, Context.RequestAborted) && await base.CanSignInAsync(user);
    }

    public override async Task<SignInResult> PasswordSignInAsync(NabuUser user, string password, bool isPersistent, bool lockoutOnFailure)
    {
        ArgumentNullException.ThrowIfNull(user);
        var result = await base.PasswordSignInAsync(user, password, isPersistent, lockoutOnFailure);

        // SEC-03: a right password with two-factor on is not a sign-in yet; the second step records the outcome.
        if (!result.RequiresTwoFactor)
        {
            await RecordAsync(user, SignInMethods.Password, result);
        }

        return result;
    }

    /// <summary>SEC-03: the second step with a code from an authenticator app; a wrong code counts towards lockout.</summary>
    public override async Task<SignInResult> TwoFactorAuthenticatorSignInAsync(string code, bool isPersistent, bool rememberClient)
    {
        var user = await GetTwoFactorAuthenticationUserAsync();
        var result = await base.TwoFactorAuthenticatorSignInAsync(code, isPersistent, rememberClient);
        if (user is not null)
        {
            await RecordAsync(user, SignInMethods.PasswordAndAuthenticator, result);
        }

        return result;
    }

    /// <summary>
    /// SEC-03: the second step with a recovery code, which then no longer works. Unlike Identity, a wrong recovery code
    /// counts towards lockout like a wrong password or authenticator code (SEC-11).
    /// </summary>
    public override async Task<SignInResult> TwoFactorRecoveryCodeSignInAsync(string recoveryCode)
    {
        var user = await GetTwoFactorAuthenticationUserAsync();
        if (user is not null && await UserManager.IsLockedOutAsync(user))
        {
            await RecordAsync(user, SignInMethods.PasswordAndRecoveryCode, SignInResult.LockedOut);
            return SignInResult.LockedOut;
        }

        var result = await base.TwoFactorRecoveryCodeSignInAsync(recoveryCode);
        if (user is not null && !result.Succeeded)
        {
            await UserManager.AccessFailedAsync(user);
            if (await UserManager.IsLockedOutAsync(user))
            {
                result = SignInResult.LockedOut;
            }
        }

        if (user is not null)
        {
            await RecordAsync(user, SignInMethods.PasswordAndRecoveryCode, result);
            if (result.Succeeded)
            {
                var left = await UserManager.CountRecoveryCodesAsync(user);
                await events.PublishAsync(new RecoveryCodeUsed(user.Id, left) { ActorUserId = user.Id }, Context.RequestAborted);
            }
        }

        return result;
    }

    public override async Task<SignInResult> ExternalLoginSignInAsync(string loginProvider, string providerKey, bool isPersistent, bool bypassTwoFactor)
    {
        var result = await base.ExternalLoginSignInAsync(loginProvider, providerKey, isPersistent, bypassTwoFactor);

        // An identity with no account yet is not a failed sign-in: the Microsoft flow goes on to provisioning, which
        // records its own outcome.
        if (result.Succeeded || result.IsLockedOut || result.IsNotAllowed)
        {
            if (await UserManager.FindByLoginAsync(loginProvider, providerKey) is { } user)
            {
                await RecordAsync(user, MethodOf(loginProvider), result);
            }
        }

        return result;
    }

    /// <summary>Signing in someone whose account was just created (setup, invitation) or provisioned (Microsoft).</summary>
    public override async Task SignInAsync(NabuUser user, AuthenticationProperties authenticationProperties, string? authenticationMethod = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        await base.SignInAsync(user, authenticationProperties, authenticationMethod);
        await events.PublishAsync(new UserSignedIn(user.Id, MethodOf(authenticationMethod)) { ActorUserId = user.Id }, Context.RequestAborted);
    }

    /// <summary>
    /// NFR-09 (ADR 0073): every new sign-in notes when it began, for the absolute session lifetime and the actions that
    /// need a recent sign-in, and gets a session of its own (ASVS 7.2.4): signing in on a browser that already has a
    /// session ends that session and starts one under a new key, so a copy of the old cookie is worth nothing. A
    /// refresh of the cookie (<see cref="RefreshSignInAsync"/>, after a profile change) keeps the session and its time.
    /// </summary>
    public override async Task SignInWithClaimsAsync(NabuUser user, AuthenticationProperties? authenticationProperties, IEnumerable<System.Security.Claims.Claim> additionalClaims)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(additionalClaims);
        authenticationProperties ??= new AuthenticationProperties();
        if (_refreshing)
        {
            // A session from before v1.0 has no sign-in time in its ticket: it counts from when it was stored.
            if (SignInTime.Of(authenticationProperties) is null && Context.Features.Get<UserSessionFeature>() is { } session)
            {
                SignInTime.Set(authenticationProperties, new DateTimeOffset(session.CreatedUtc, TimeSpan.Zero));
            }

            await base.SignInWithClaimsAsync(user, authenticationProperties, additionalClaims);
            return;
        }

        // The session begins now. ASVS 6.8.4: when a provider's ID token says when the person last authenticated there
        // (auth_time), that is what counts for a recent sign-in, so a provider that ignores prompt=login does not make
        // an old sign-in look recent. (Only for that: the provider's own session may be older than Nabu's limits.)
        var now = time.GetUtcNow();
        SignInTime.Set(authenticationProperties, now);
        var authenticated = additionalClaims.Any(c => c.Type == System.Security.Claims.ClaimTypes.AuthenticationMethod) ? await ProviderAuthenticationTimeAsync() : null;
        SignInTime.SetAuthenticated(authenticationProperties, authenticated is { } at && at < now ? at : now);
        if (Context.CurrentSessionId() is null)
        {
            await base.SignInWithClaimsAsync(user, authenticationProperties, additionalClaims);
            return;
        }

        // The cookie handler of this request knows the old session and would only renew it, so the old session ends
        // and a fresh handler, which finds no session behind the cookie, stores a new one.
        await Context.SignOutAsync(AuthenticationScheme);
        var principal = await CreateUserPrincipalAsync(user);
        foreach (var claim in additionalClaims)
        {
            principal.Identities.First().AddClaim(claim);
        }

        var handler = await new AuthenticationHandlerProvider(_schemes).GetHandlerAsync(Context, AuthenticationScheme) as IAuthenticationSignInHandler
            ?? throw new InvalidOperationException($"The '{AuthenticationScheme}' scheme cannot sign in.");
        await handler.SignInAsync(principal, authenticationProperties);
        Context.User = principal;
    }

    /// <summary>Refreshes the cookie after a change to the account; the sign-in and its session stay as they are.</summary>
    public override async Task RefreshSignInAsync(NabuUser user)
    {
        _refreshing = true;
        try
        {
            await base.RefreshSignInAsync(user);
        }
        finally
        {
            _refreshing = false;
        }
    }

    public override async Task SignOutAsync()
    {
        var userId = Context.User.FindUserId();
        await base.SignOutAsync();
        if (userId is { } id)
        {
            await events.PublishAsync(new UserSignedOut(id) { ActorUserId = id }, Context.RequestAborted);
        }
    }

    /// <summary>
    /// During a sign-in with Microsoft or another provider (Identity marks those with an authentication method claim):
    /// the <c>auth_time</c> of its ID token (mapped or not), if it sent one. Otherwise, as for a password, now.
    /// </summary>
    private async Task<DateTimeOffset?> ProviderAuthenticationTimeAsync()
    {
        var external = await Context.AuthenticateAsync(IdentityConstants.ExternalScheme);
        var principal = external.Principal;
        return SignInTime.FromClaim((principal?.FindFirst("auth_time") ?? principal?.FindFirst(System.Security.Claims.ClaimTypes.AuthenticationInstant))?.Value);
    }

    private async Task RecordAsync(NabuUser user, string method, SignInResult result)
    {
        DomainEvent recorded = result.Succeeded
            ? new UserSignedIn(user.Id, method)
            : new UserSignInFailed(user.Id, method, result.IsLockedOut ? UserSignInFailed.LockedOut : result.IsNotAllowed ? await NotAllowedReasonAsync(user) : UserSignInFailed.InvalidCredentials);
        await events.PublishAsync(recorded with { ActorUserId = user.Id }, Context.RequestAborted);
    }

    /// <summary>USR-08, SEC-20: the audit log tells a deactivated or blocked account from one that may not sign in yet (unconfirmed).</summary>
    private async Task<string> NotAllowedReasonAsync(NabuUser user) =>
        user.DeactivatedUtc is not null ? UserSignInFailed.Deactivated
        : await blocks.IsUserBlockedAsync(user.Id, Context.RequestAborted) ? UserSignInFailed.Blocked
        : UserSignInFailed.NotAllowed;

    /// <summary>The audit log's name for a sign-in method: the scheme of an OpenID Connect provider (SEC-04), such as <c>oidc-keycloak</c>.</summary>
    private static string MethodOf(string? scheme) =>
        string.Equals(scheme, MicrosoftSignIn.Scheme, StringComparison.Ordinal) ? SignInMethods.Microsoft
        : Infrastructure.Configuration.OpenIdConnectProvidersOptions.IdOf(scheme) is not null ? scheme!
        : SignInMethods.Password;
}
