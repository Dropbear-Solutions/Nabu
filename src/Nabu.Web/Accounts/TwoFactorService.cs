using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Nabu.Core.Events;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Identity;
using Net.Codecrete.QrCodeGenerator;

namespace Nabu.Web.Accounts;

/// <summary>An authenticator app being set up: the key to type in, and the same as a QR code (inline SVG).</summary>
public sealed record AuthenticatorSetup(string Key, string Uri, string QrSvg)
{
    /// <summary>The key in groups of four, as people type it.</summary>
    public string Grouped => string.Join(' ', Enumerable.Range(0, (Key.Length + 3) / 4).Select(i => Key.Substring(i * 4, Math.Min(4, Key.Length - (i * 4)))));
}

/// <summary>Whether two-factor sign-in is on, how many recovery codes are left, and whether the account has a password at all.</summary>
public sealed record TwoFactorStatus(bool Enabled, int RecoveryCodesLeft, bool HasPassword);

/// <summary>What a change to two-factor sign-in came to.</summary>
public enum TwoFactorOutcome
{
    Done,
    WrongPassword,
    WrongCode,
    LockedOut,
    NothingToConfirm,
}

/// <summary>
/// SEC-03 (ADR 0036): two-factor sign-in with an authenticator app, for accounts that sign in with a password
/// (Microsoft and other identity providers bring their own). A new app's key is kept aside until a code from the app
/// proves it is set up, so an app already in use keeps working until then. Every change asks for the password: someone
/// who has taken over a signed-in browser cannot add their own phone, take away the owner's or read new recovery
/// codes. Turning it on, moving it and turning it off sign every other browser out at once (SEC-12, ADR 0038) and
/// change the security stamp; this browser is signed in afresh.
/// </summary>
public sealed class TwoFactorService(
    UserManager<NabuUser> users,
    SignInManager<NabuUser> signIn,
    IUserStore<NabuUser> store,
    IDataProtectionProvider protection,
    IPublicUrls urls,
    IDomainEvents events,
    UserSessionService sessions,
    IHttpContextAccessor http,
    TimeProvider time)
{
    public const int RecoveryCodeCount = 10;

    private const string PendingKeyName = "PendingAuthenticatorKey";

    private readonly IDataProtector _protector = protection.CreateProtector("Nabu.TwoFactor.v1");

    public async Task<TwoFactorStatus> StatusAsync(NabuUser user) =>
        new(await users.GetTwoFactorEnabledAsync(user), await users.CountRecoveryCodesAsync(user), await users.HasPasswordAsync(user));

    /// <summary>Starts setting up an app with a new key, kept aside until a code from the app is confirmed.</summary>
    public async Task<AuthenticatorSetup> BeginAsync(NabuUser user)
    {
        var key = Totp.NewKey();
        await users.SetAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, PendingKeyName, _protector.Protect(key));
        return Describe(user, key);
    }

    /// <summary>The set-up in progress, to show it again after a wrong code; null if there is none.</summary>
    public async Task<AuthenticatorSetup?> PendingAsync(NabuUser user) =>
        await PendingKeyAsync(user) is { } key ? Describe(user, key) : null;

    /// <summary>
    /// Finishes setting up an app: with the password and a code from the app, the new key replaces any old one, two-factor
    /// sign-in is on, and new recovery codes are made (returned to show once).
    /// </summary>
    public async Task<(TwoFactorOutcome Outcome, IReadOnlyList<string>? RecoveryCodes)> ConfirmAsync(NabuUser user, string? password, string? code)
    {
        if (await CheckPasswordAsync(user, password) is { } refused)
        {
            return (refused, null);
        }

        if (await PendingKeyAsync(user) is not { } key || Totp.FromBase32(key) is not { } bytes)
        {
            return (TwoFactorOutcome.NothingToConfirm, null);
        }

        if (Totp.Match(bytes, code, time.GetUtcNow(), null) is not { } step)
        {
            return (TwoFactorOutcome.WrongCode, null);
        }

        var wasEnabled = await users.GetTwoFactorEnabledAsync(user);
        await ((IUserAuthenticatorKeyStore<NabuUser>)store).SetAuthenticatorKeyAsync(user, key, CancellationToken.None);
        await users.SetAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, NabuAuthenticatorTokenProvider.LastStepName, step.ToString(CultureInfo.InvariantCulture));
        await users.RemoveAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, PendingKeyName);
        await users.SetTwoFactorEnabledAsync(user, true);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))?.ToList() ?? [];
        await EndOtherSessionsAsync(user);
        await signIn.RefreshSignInAsync(user);
        await PublishAsync(user, wasEnabled ? TwoFactorChanged.AppChanged : TwoFactorChanged.Enabled);
        return (TwoFactorOutcome.Done, codes);
    }

    /// <summary>Replaces the recovery codes (the old ones stop working); returns the new ones to show once.</summary>
    public async Task<(TwoFactorOutcome Outcome, IReadOnlyList<string>? RecoveryCodes)> ReplaceRecoveryCodesAsync(NabuUser user, string? password)
    {
        if (await CheckPasswordAsync(user, password) is { } refused)
        {
            return (refused, null);
        }

        if (!await users.GetTwoFactorEnabledAsync(user))
        {
            return (TwoFactorOutcome.NothingToConfirm, null);
        }

        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))?.ToList() ?? [];
        await PublishAsync(user, TwoFactorChanged.RecoveryCodesReplaced);
        return (TwoFactorOutcome.Done, codes);
    }

    /// <summary>Turns two-factor sign-in off and forgets the app's key, the recovery codes and remembered browsers.</summary>
    public async Task<TwoFactorOutcome> DisableAsync(NabuUser user, string? password)
    {
        if (await CheckPasswordAsync(user, password) is { } refused)
        {
            return refused;
        }

        await ForgetAsync(user);
        await EndOtherSessionsAsync(user);
        await signIn.ForgetTwoFactorClientAsync();
        await signIn.RefreshSignInAsync(user);
        await PublishAsync(user, TwoFactorChanged.Disabled);
        return TwoFactorOutcome.Done;
    }

    /// <summary>
    /// For the server's operator only (<c>user reset-2fa</c>): turns two-factor sign-in off for someone who has lost both
    /// their app and their recovery codes, without their password. Every session of theirs ends at once, and a
    /// workspace that requires it asks them to set it up again after they sign in with their password.
    /// </summary>
    public async Task ResetAsync(NabuUser user)
    {
        await ForgetAsync(user);
        await sessions.EndOthersAsync(user.Id, keep: null, CancellationToken.None);
        await events.PublishAsync(new TwoFactorChanged(user.Id, TwoFactorChanged.ResetByOperator), CancellationToken.None);
    }

    /// <summary>SEC-12 (ADR 0038): every browser signed in to the account but this one is signed out at once.</summary>
    private async Task EndOtherSessionsAsync(NabuUser user) =>
        await sessions.EndOthersAsync(user.Id, http.HttpContext?.CurrentSessionId(), CancellationToken.None);

    /// <summary>Forgets the app's key, the recovery codes and any set-up in progress, and turns two-factor sign-in off.</summary>
    private async Task ForgetAsync(NabuUser user)
    {
        await users.RemoveAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, NabuUserStore.AuthenticatorKeyName);
        await users.RemoveAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, NabuUserStore.RecoveryCodesName);
        await users.RemoveAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, NabuAuthenticatorTokenProvider.LastStepName);
        await users.RemoveAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, PendingKeyName);
        await users.SetTwoFactorEnabledAsync(user, false);
    }

    /// <summary>The <c>otpauth://</c> address apps read, naming this server, and its QR code.</summary>
    private AuthenticatorSetup Describe(NabuUser user, string key)
    {
        var issuer = string.Create(CultureInfo.InvariantCulture, $"Nabu ({urls.BaseUri.Host})");
        var account = user.Email ?? user.UserName ?? user.Id.ToString();
        var uri = string.Create(
            CultureInfo.InvariantCulture,
            $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={key}&issuer={Uri.EscapeDataString(issuer)}&digits={Totp.Digits}&period={Totp.StepSeconds}");
        var svg = QrCode.EncodeText(uri, QrCode.Ecc.Medium).ToSvgString(4, "#000000", "#ffffff");
        return new AuthenticatorSetup(key, uri, svg[svg.IndexOf("<svg", StringComparison.Ordinal)..]);
    }

    private async Task<string?> PendingKeyAsync(NabuUser user)
    {
        var stored = await users.GetAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, PendingKeyName);
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(stored);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Null when the password is right; a wrong one counts towards lockout like a failed sign-in (SEC-11).</summary>
    private async Task<TwoFactorOutcome?> CheckPasswordAsync(NabuUser user, string? password)
    {
        if (await users.IsLockedOutAsync(user))
        {
            return TwoFactorOutcome.LockedOut;
        }

        if (!string.IsNullOrEmpty(password) && await users.CheckPasswordAsync(user, password))
        {
            await users.ResetAccessFailedCountAsync(user);
            return null;
        }

        await users.AccessFailedAsync(user);
        return await users.IsLockedOutAsync(user) ? TwoFactorOutcome.LockedOut : TwoFactorOutcome.WrongPassword;
    }

    private Task PublishAsync(NabuUser user, string change) =>
        events.PublishAsync(new TwoFactorChanged(user.Id, change) { ActorUserId = user.Id }, CancellationToken.None);
}
