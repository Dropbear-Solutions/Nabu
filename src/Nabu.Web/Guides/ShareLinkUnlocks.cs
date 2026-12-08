using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Nabu.Infrastructure.Guides;

namespace Nabu.Web.Guides;

/// <summary>
/// SHR-04 (ADR 0060): the cookie a browser keeps for each share link it unlocked with a password: the link and the
/// password's stamp, sealed with Data Protection for <see cref="Lifetime"/>. A new password (a new stamp), a removed
/// one or a revoked link ends it, since the link is checked again on every request.
/// </summary>
public sealed class ShareLinkUnlocks(IDataProtectionProvider dataProtection)
{
    /// <summary>NFR-09 (ADR 0073, ASVS 3.3.1): a <c>__Host-</c> cookie, so only this site, over HTTPS, can set it.</summary>
    public const string CookiePrefix = "__Host-nabu-link-";

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private ITimeLimitedDataProtector Protector => dataProtection.CreateProtector("Nabu.ShareLinks.Unlock.v1").ToTimeLimitedDataProtector();

    /// <summary>Remembers in the visitor's browser that they gave the link's password.</summary>
    public void Remember(HttpContext context, ShareLinkKey key)
    {
        ArgumentNullException.ThrowIfNull(context);
        var value = Protector.Protect(Value(key), DateTimeOffset.UtcNow.Add(Lifetime));
        context.Response.Cookies.Append(CookiePrefix + key.LinkId.ToString("N"), value, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = Lifetime,
            IsEssential = true,
        });
    }

    /// <summary>Whether this browser gave the current password of a link, for <see cref="GuideSharingService.ResolveAsync"/>.</summary>
    public Func<ShareLinkKey, bool> For(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return key =>
        {
            if (!context.Request.Cookies.TryGetValue(CookiePrefix + key.LinkId.ToString("N"), out var value) || string.IsNullOrEmpty(value))
            {
                return false;
            }

            try
            {
                return string.Equals(Protector.Unprotect(value, out _), Value(key), StringComparison.Ordinal);
            }
            catch (CryptographicException)
            {
                return false;
            }
        };
    }

    private static string Value(ShareLinkKey key) => $"{key.LinkId:N}.{key.PasswordStamp:N}";
}
