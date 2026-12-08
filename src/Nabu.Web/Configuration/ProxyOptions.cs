using System.ComponentModel.DataAnnotations;
using System.Net;

namespace Nabu.Web.Configuration;

public enum ProxyMode
{
    /// <summary>No reverse proxy (local development): forwarded headers are ignored.</summary>
    None,

    /// <summary>DEP-16: traffic arrives through a cloudflared container; the client IP comes from <c>CF-Connecting-IP</c>.</summary>
    Cloudflare,

    /// <summary>DEP-17: traffic arrives through Nginx / Nginx Proxy Manager; the client IP comes from <c>X-Forwarded-For</c>.</summary>
    Nginx,
}

/// <summary>DEP-18: which reverse proxy sits in front of the app, and which networks it may connect from.</summary>
public sealed class ProxyOptions : IValidatableObject
{
    public const string SectionName = "Proxy";

    public ProxyMode Mode { get; set; } = ProxyMode.None;

    /// <summary>
    /// Trust the subnets of the container's own network interfaces. The web container publishes no ports, so only
    /// containers on those Docker networks can reach it.
    /// </summary>
    public bool AutoDetectNetworks { get; set; } = true;

    /// <summary>Extra trusted proxy networks in CIDR notation, e.g. <c>172.20.0.0/16</c>.</summary>
    public List<string> KnownNetworks { get; set; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var network in KnownNetworks)
        {
            if (!IPNetwork.TryParse(network, out _))
            {
                yield return new ValidationResult($"Proxy:KnownNetworks contains '{network}', which is not a CIDR network such as 172.20.0.0/16.", [nameof(KnownNetworks)]);
            }
        }
    }
}
