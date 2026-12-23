using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Nabu.Core.HoneyTraps;
using Nabu.Web.Accounts;

namespace Nabu.Web.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): the link on every page that nobody can see (<c>_HoneyLink</c>), for crawlers that follow whatever
/// they find. Each visitor's names them, encrypted: their account, or their address when nobody is signed in. So whoever
/// follows it read the page it was on themselves, and nobody can get someone else blocked by sending them a copy.
/// </summary>
internal sealed class HiddenLinks(IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("Nabu.HoneyTraps.HiddenLink.v1");

    /// <summary>The address of the link on a page for this request's visitor.</summary>
    public string For(HttpContext context) => DecoyAddresses.BaitFolder + "/" + _protector.Protect(VisitorOf(context));

    /// <summary>Whether this request follows a link that was made for its visitor.</summary>
    public bool IsFollowed(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Request.Path.StartsWithSegments(DecoyAddresses.BaitFolder, out var rest) || rest.Value is not { Length: > 1 } token)
        {
            return false;
        }

        try
        {
            return string.Equals(_protector.Unprotect(token.Trim('/')), VisitorOf(context), StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static string VisitorOf(HttpContext context) =>
        context.User.FindUserId()?.ToString("N")
        ?? (context.Connection.RemoteIpAddress is { } address ? VisitorNetwork.Of(address).ToString() : "unknown");
}
