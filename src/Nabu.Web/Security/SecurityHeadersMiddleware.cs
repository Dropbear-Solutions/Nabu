using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Nabu.Web.Security;

/// <summary>SEC-14: per-request CSP nonce, exposed to Razor views through <see cref="HttpContextCspExtensions.GetCspNonce"/>.</summary>
public static class HttpContextCspExtensions
{
    private const string NonceKey = "Nabu.CspNonce";

    public static string GetCspNonce(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(NonceKey, out var existing) && existing is string nonce)
        {
            return nonce;
        }

        nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        context.Items[NonceKey] = nonce;
        return nonce;
    }
}

/// <summary>
/// SEC-14: strict security headers on every response. NFR-09 (ADR 0073): responses that say nothing about caching are
/// not stored (ASVS 14.3.2), and TRACE and TRACK are refused (ASVS 13.4.4).
/// </summary>
internal sealed class SecurityHeadersMiddleware(RequestDelegate next, IOptions<ContentSecurityPolicyOptions> cspOptions)
{
    /// <summary>The <c>Cache-Control</c> of a response that sets none: pages, API answers and files are not stored.</summary>
    public const string DefaultCacheControl = "no-store";

    public Task InvokeAsync(HttpContext context)
    {
        var csp = cspOptions.Value;
        var nonce = context.GetCspNonce();
        var headers = context.Response.Headers;

        headers.ContentSecurityPolicy = string.Join("; ",
            "default-src 'self'",
            $"script-src 'self' 'nonce-{nonce}'",
            "style-src 'self'",
            $"img-src {string.Join(' ', csp.ImageSource)}",
            "font-src 'self'",
            $"connect-src {string.Join(' ', csp.ConnectSource)}",
            "media-src 'self'",
            "object-src 'none'",
            "base-uri 'none'",
            $"form-action {string.Join(' ', csp.FormAction)}",
            "frame-ancestors 'self'",
            "frame-src 'self'",
            "worker-src 'self' blob:",
            "manifest-src 'self'");
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "SAMEORIGIN";
        headers["Referrer-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), serial=(), bluetooth=(), clipboard-write=(self)";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";

        // Static files and the endpoints that may be cached say so themselves (immutable files, signed media links).
        context.Response.OnStarting(static state =>
        {
            var response = (HttpResponse)state;
            if (string.IsNullOrEmpty(response.Headers.CacheControl))
            {
                response.Headers.CacheControl = DefaultCacheControl;
            }

            return Task.CompletedTask;
        }, context.Response);

        if (HttpMethods.IsTrace(context.Request.Method) || string.Equals(context.Request.Method, "TRACK", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return Task.CompletedTask;
        }

        return next(context);
    }
}

/// <summary>PAG-02 (ADR 0059): per-response changes to the security headers.</summary>
internal static class SecurityHeaders
{
    /// <summary>The players a page may embed: YouTube without cookies, and Vimeo.</summary>
    public const string VideoPlayers = "https://www.youtube-nocookie.com https://player.vimeo.com";

    /// <summary>
    /// Lets this response frame the two video players, and nothing else, for a page that shows a YouTube or Vimeo
    /// video. The players only load when the reader asks for the video.
    /// </summary>
    /// <summary>
    /// SHR-06 (ADR 0060): lets the sites in <paramref name="origins"/> (checked origins, <see cref="Nabu.Core.Workspaces.EmbedSites"/>)
    /// show this response in a frame. <c>X-Frame-Options</c> goes: it cannot name sites, and browsers that know
    /// <c>frame-ancestors</c> follow that.
    /// </summary>
    public static void AllowFraming(HttpContext context, IReadOnlyCollection<string> origins)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(origins);
        var headers = context.Response.Headers;
        headers.Remove("X-Frame-Options");
        if (origins.Count > 0)
        {
            headers.ContentSecurityPolicy = headers.ContentSecurityPolicy.ToString().Replace("frame-ancestors 'self'", "frame-ancestors 'self' " + string.Join(' ', origins), StringComparison.Ordinal);
        }
    }

    public static void AllowVideoPlayers(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = headers.ContentSecurityPolicy.ToString().Replace("frame-src 'self'", "frame-src 'self' " + VideoPlayers, StringComparison.Ordinal);
    }
}
