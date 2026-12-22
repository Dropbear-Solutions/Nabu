using System.Net;
using System.Net.Sockets;

namespace Nabu.Core.HoneyTraps;

/// <summary>
/// SEC-20: what blocking an IP address covers: an IPv4 address alone, or the /64 network of an IPv6 address, because one
/// visitor has a whole /64 to pick addresses from (the rate limits group visitors the same way, SEC-11).
/// </summary>
/// <param name="Address">The IPv4 address, or the first address of the IPv6 network.</param>
public readonly record struct VisitorNetwork(IPAddress Address)
{
    private const int IPv6Prefix = 64;

    /// <summary>The network <paramref name="address"/> belongs to; an IPv4 address written as IPv6 counts as IPv4.</summary>
    public static VisitorNetwork Of(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return new VisitorNetwork(address);
        }

        // Without the zone (%eth0), which says nothing about the visitor.
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(IPv6Prefix / 8).Clear();
        return new VisitorNetwork(new IPAddress(bytes));
    }

    /// <summary>
    /// Reads an address (<c>203.0.113.7</c>, <c>2001:db8:1:2::9</c>) or a network as it is written here
    /// (<c>203.0.113.7/32</c>, <c>2001:db8:1:2::/64</c>). A range of any other size is not one visitor's.
    /// </summary>
    public static bool TryParse(string? text, out VisitorNetwork network)
    {
        network = default;
        var parts = (text ?? string.Empty).Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address))
        {
            return false;
        }

        network = Of(address);
        return parts.Length == 1 || parts[1] == network.PrefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>As people read it, and as it is stored: <c>203.0.113.7</c> or <c>2001:db8:1:2::/64</c>.</summary>
    public override string ToString() => Address.AddressFamily == AddressFamily.InterNetworkV6 ? Address + "/64" : Address.ToString();

    private int PrefixLength => Address.AddressFamily == AddressFamily.InterNetworkV6 ? IPv6Prefix : 32;
}
