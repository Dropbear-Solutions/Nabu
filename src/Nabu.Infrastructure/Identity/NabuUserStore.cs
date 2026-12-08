using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Identity;

/// <summary>
/// SEC-03 (ADR 0036): Identity's user store, except that the authenticator key and the recovery codes are encrypted
/// with Data Protection before they are stored (Identity would store both as plain text in <c>AspNetUserTokens</c>).
/// They do not show up in a query or an export of the table, and with encryption at rest on (SEC-10, ADR 0018), whose
/// key also encrypts the key ring, a copy of the database alone does not give anyone a working second factor.
/// NFR-09 (ADR 0073, ASVS 6.5.2): inside that envelope each recovery code is kept only as a salted hash
/// (<see cref="RecoveryCodeHash"/>); codes stored before v1.0 are hashed the next time one of them is used.
/// </summary>
public sealed class NabuUserStore(NabuDbContext context, IDataProtectionProvider protection, IdentityErrorDescriber? describer = null)
    : UserOnlyStore<NabuUser, NabuDbContext, Guid>(context, describer)
{
    /// <summary>The <c>LoginProvider</c> of Nabu's own entries in <c>AspNetUserTokens</c>.</summary>
    public const string TokenProvider = "[Nabu]";

    public const string AuthenticatorKeyName = "AuthenticatorKey";

    public const string RecoveryCodesName = "RecoveryCodes";

    private readonly IDataProtector _protector = protection.CreateProtector("Nabu.TwoFactor.v1");

    public override Task SetAuthenticatorKeyAsync(NabuUser user, string key, CancellationToken cancellationToken) =>
        SetTokenAsync(user, TokenProvider, AuthenticatorKeyName, _protector.Protect(key), cancellationToken);

    public override async Task<string?> GetAuthenticatorKeyAsync(NabuUser user, CancellationToken cancellationToken) =>
        Unprotect(await GetTokenAsync(user, TokenProvider, AuthenticatorKeyName, cancellationToken));

    /// <summary>Keeps <paramref name="recoveryCodes"/> (new codes, or the hashes of those left) as hashes only.</summary>
    public override Task ReplaceCodesAsync(NabuUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recoveryCodes);
        var hashes = recoveryCodes.Select(c => RecoveryCodeHash.IsHash(c) ? c : RecoveryCodeHash.Hash(c));
        return SetTokenAsync(user, TokenProvider, RecoveryCodesName, _protector.Protect(string.Join(';', hashes)), cancellationToken);
    }

    public override async Task<bool> RedeemCodeAsync(NabuUser user, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        var codes = await CodesAsync(user, cancellationToken);
        var match = codes.FirstOrDefault(stored => RecoveryCodeHash.Matches(stored, code));
        if (match is null)
        {
            return false;
        }

        codes.Remove(match);
        await ReplaceCodesAsync(user, codes, cancellationToken);
        return true;
    }

    public override async Task<int> CountCodesAsync(NabuUser user, CancellationToken cancellationToken) =>
        (await CodesAsync(user, cancellationToken)).Count;

    private async Task<List<string>> CodesAsync(NabuUser user, CancellationToken cancellationToken) =>
        Unprotect(await GetTokenAsync(user, TokenProvider, RecoveryCodesName, cancellationToken)) is { Length: > 0 } stored
            ? [.. stored.Split(';', StringSplitOptions.RemoveEmptyEntries)]
            : [];

    /// <summary>The stored value decrypted; null when there is none or it can no longer be decrypted (lost keys).</summary>
    private string? Unprotect(string? stored)
    {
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
}

/// <summary>
/// SEC-03 (ADR 0036): checks authenticator-app codes (RFC 6238), accepting each code once: the last step used is
/// remembered, so a code seen over someone's shoulder or replayed from a log cannot be used again in its 90 seconds.
/// Apps make the codes; Nabu never generates one.
/// </summary>
public sealed class NabuAuthenticatorTokenProvider(TimeProvider time) : IUserTwoFactorTokenProvider<NabuUser>
{
    public const string ProviderName = "NabuAuthenticator";

    public const string LastStepName = "AuthenticatorLastStep";

    public async Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<NabuUser> manager, NabuUser user)
    {
        ArgumentNullException.ThrowIfNull(manager);
        return !string.IsNullOrEmpty(await manager.GetAuthenticatorKeyAsync(user));
    }

    public Task<string> GenerateAsync(string purpose, UserManager<NabuUser> manager, NabuUser user) => Task.FromResult(string.Empty);

    public async Task<bool> ValidateAsync(string purpose, string token, UserManager<NabuUser> manager, NabuUser user)
    {
        ArgumentNullException.ThrowIfNull(manager);
        if (Totp.FromBase32(await manager.GetAuthenticatorKeyAsync(user)) is not { } key)
        {
            return false;
        }

        var last = long.TryParse(await manager.GetAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, LastStepName), out var step) ? step : (long?)null;
        if (Totp.Match(key, token, time.GetUtcNow(), last) is not { } matched)
        {
            return false;
        }

        await manager.SetAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, LastStepName, matched.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }
}

/// <summary>
/// NFR-09 (ADR 0073, ASVS 6.5.2): a recovery code as it is stored, PBKDF2-HMAC-SHA256 with a 128-bit random salt.
/// A code has about 50 bits of entropy (ten characters from 32), so fewer iterations than a password needs make a
/// guess just as costly, and checking all ten codes stays quick. Codes are compared ignoring case and the spaces
/// around them.
/// </summary>
public static class RecoveryCodeHash
{
    public const string Prefix = "p1$";

    public const int Iterations = 10_000;

    private const int SaltBytes = 16;

    private const int HashBytes = 32;

    public static bool IsHash(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return stored.StartsWith(Prefix, StringComparison.Ordinal);
    }

    public static string Hash(string code)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return Prefix + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(Derive(code, salt));
    }

    /// <summary>Whether <paramref name="code"/> is the code stored as <paramref name="stored"/>: a hash, or a code stored before v1.0.</summary>
    public static bool Matches(string stored, string code)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(code);
        if (!IsHash(stored))
        {
            return CryptographicOperations.FixedTimeEquals(Normalize(stored), Normalize(code));
        }

        var parts = stored[Prefix.Length..].Split('$');
        if (parts.Length != 2)
        {
            return false;
        }

        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(parts[1]), Derive(code, Convert.FromBase64String(parts[0])));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Derive(string code, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Normalize(code), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);

    private static byte[] Normalize(string code) => System.Text.Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant());
}
