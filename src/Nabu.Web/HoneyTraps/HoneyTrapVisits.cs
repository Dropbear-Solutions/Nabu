using System.Net;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Web.Accounts;
using Nabu.Web.Configuration;

namespace Nabu.Web.HoneyTraps;

/// <summary>SEC-20: how a request came about, as the browser tells it.</summary>
public enum VisitOrigin
{
    /// <summary>The visitor's own doing: typed, sent by a program, or by a script they ran themselves.</summary>
    Own,

    /// <summary>They followed a link on some page.</summary>
    FollowedLink,

    /// <summary>
    /// Their browser fetched it without their knowing: another site's page has it as an image or in a frame, or the
    /// browser loads links ahead of time.
    /// </summary>
    Unknowing,
}

/// <summary>
/// SEC-20 (ADR 0091): turns a request into what the honey traps go by: who, from where, and whether it was their own
/// doing. Anyone can put a link to a decoy, or an image with its address, on a page of their own and have other people's
/// browsers ask Nabu for it. Browsers say so (Fetch Metadata, which a page cannot change), and nobody is blocked for it.
/// A program that sends such a header itself escapes the traps that are addresses; it might as well not ask for them.
/// </summary>
public sealed class HoneyTrapVisits(IOptions<ForwardedHeadersOptions> forwarded, IOptions<ProxyOptions> proxy)
{
    /// <summary>A visit to <paramref name="trap"/> by whoever makes the request.</summary>
    public HoneyTrapVisit From(HttpContext context, HoneyTrapKind trap, string what, bool followedLink = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var address = context.Connection.RemoteIpAddress;

        // Cloudflare adds these to every request it passes on; from anywhere else they would be the visitor's own words.
        var cloudflare = proxy.Value.Mode == ProxyMode.Cloudflare;
        return new HoneyTrapVisit(trap, what)
        {
            Method = request.Method,
            UserId = context.User.FindUserId(),
            Address = address,
            FromProxy = address is not null && IsProxy(address),
            FollowedLink = followedLink,
            UserAgent = request.Headers.UserAgent.ToString(),
            Referrer = request.Headers.Referer.ToString(),
            Country = cloudflare ? request.Headers["CF-IPCountry"].ToString() : null,
            RayId = cloudflare ? request.Headers["CF-Ray"].ToString() : null,
        };
    }

    public static VisitOrigin OriginOf(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Headers["Sec-Purpose"].ToString().Contains("prefetch", StringComparison.OrdinalIgnoreCase))
        {
            return VisitOrigin.Unknowing;
        }

        var opened = request.Headers["Sec-Fetch-Dest"] == "document";
        return request.Headers["Sec-Fetch-Site"].ToString() switch
        {
            // On Nabu's own pages people can write links, but nothing that loads by itself (RichTextSanitizer).
            "same-origin" => opened ? VisitOrigin.FollowedLink : VisitOrigin.Own,
            "same-site" or "cross-site" => opened ? VisitOrigin.FollowedLink : VisitOrigin.Unknowing,
            _ => VisitOrigin.Own,
        };
    }

    /// <summary>Whether the address is a trusted proxy's (DEP-18), which did not say who the visitor is.</summary>
    private bool IsProxy(IPAddress address)
    {
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return forwarded.Value.KnownProxies.Contains(plain) || forwarded.Value.KnownIPNetworks.Any(network => network.Contains(plain));
    }
}
