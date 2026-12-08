using System.Net;
using IPNetwork = System.Net.IPNetwork;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace Nabu.Web.Configuration;

/// <summary>
/// DEP-18: trusts forwarded headers only from the proxy networks. In Cloudflare mode the client IP is read from
/// <c>CF-Connecting-IP</c>; in Nginx mode from <c>X-Forwarded-For</c>. The scheme comes from <c>X-Forwarded-Proto</c>.
/// The Host header is never trusted: absolute URLs are built from PublicBaseUrl instead.
/// </summary>
internal sealed class ForwardedHeadersSetup(IOptions<ProxyOptions> proxyOptions, ILogger<ForwardedHeadersSetup> logger)
    : IConfigureOptions<ForwardedHeadersOptions>
{
    public void Configure(ForwardedHeadersOptions options)
    {
        var proxy = proxyOptions.Value;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();

        if (proxy.Mode == ProxyMode.None)
        {
            options.ForwardedHeaders = ForwardedHeaders.None;
            return;
        }

        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        options.RequireHeaderSymmetry = false;
        if (proxy.Mode == ProxyMode.Cloudflare)
        {
            options.ForwardedForHeaderName = "CF-Connecting-IP";
        }

        var networks = proxy.KnownNetworks.Select(n => IPNetwork.Parse(n)).ToList();
        if (proxy.AutoDetectNetworks)
        {
            networks.AddRange(DetectAttachedNetworks());
        }

        foreach (var network in networks.Distinct())
        {
            options.KnownIPNetworks.Add(network);
        }

        logger.LogInformation("Proxy mode {Mode}: trusting forwarded headers from {Networks}.", proxy.Mode, string.Join(", ", networks.Distinct()));
    }

    /// <summary>The subnets of every IPv4/IPv6 address assigned to this container (each Docker network it joins).</summary>
    internal static IEnumerable<IPNetwork> DetectAttachedNetworks()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) || address.IsIPv6LinkLocal)
                {
                    continue;
                }

                var prefix = unicast.PrefixLength;
                if (prefix <= 0)
                {
                    continue;
                }

                yield return new IPNetwork(Mask(address, prefix), prefix);
            }
        }
    }

    internal static IPAddress Mask(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = Math.Clamp(prefixLength - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }

        return new IPAddress(bytes);
    }
}
