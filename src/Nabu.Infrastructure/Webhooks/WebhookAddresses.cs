using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>
/// EXT-03 (ADR 0065), SSRF defence: which addresses a webhook may connect to. Only public unicast addresses, unless the
/// operator lists the host in <see cref="WebhookOptions.AllowedPrivateHosts"/> or lets every private network address
/// through (<see cref="WebhookOptions.AllowPrivateNetworkTargets"/>). The check is made on the address the
/// connection is opened to, after the name is looked up, so a name that later points somewhere else (DNS rebinding)
/// gains nothing.
/// </summary>
public sealed class WebhookAddresses(IOptionsMonitor<WebhookOptions> options)
{
    /// <summary>Whether a connection to <paramref name="address"/>, found for <paramref name="host"/>, may be opened.</summary>
    public bool Allows(string host, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return IsPublic(address)
            || (options.CurrentValue.AllowPrivateNetworkTargets && IsPrivateNetwork(address))
            || AllowsPrivate(host);
    }

    /// <summary>
    /// Whether <paramref name="address"/> is on a private network: RFC 1918, carrier-grade NAT (RFC 6598) or IPv6
    /// unique local (fc00::/7). Loopback and link-local addresses are not: they reach the server itself and the cloud
    /// metadata service.
    /// </summary>
    public static bool IsPrivateNetwork(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var b = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => b[0] == 10
                || (b[0] == 172 && (b[1] & 0xF0) == 16)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && (b[1] & 0xC0) == 64),
            AddressFamily.InterNetworkV6 => (b[0] & 0xFE) == 0xFC,
            _ => false,
        };
    }

    /// <summary>Whether the operator lets <paramref name="host"/> be on a private network.</summary>
    public bool AllowsPrivate(string? host)
    {
        var allowed = options.CurrentValue.AllowedPrivateHosts;
        if (allowed.Count == 0 || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var name = Normalize(host);
        return allowed.Any(a => a.Trim() == "*" || string.Equals(Normalize(a), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether <paramref name="address"/> is a public unicast address: not loopback, private (RFC 1918, unique local),
    /// shared (CGNAT), link-local (and so the cloud metadata service), multicast, documentation, benchmarking or reserved.
    /// An IPv6 address that carries an IPv4 one (mapped, NAT64, 6to4) is judged by the IPv4 address.
    /// </summary>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var length))
        {
            return false;
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork when length == 4 => IsPublicV4(bytes[..4]),
            AddressFamily.InterNetworkV6 when length == 16 => IsPublicV6(bytes[..16]),
            _ => false,
        };
    }

    private static bool IsPublicV4(ReadOnlySpan<byte> b) =>
        !(b[0] == 0 // "this network"
          || b[0] == 10 // private
          || (b[0] == 100 && (b[1] & 0xC0) == 64) // shared address space (carrier-grade NAT)
          || b[0] == 127 // loopback
          || (b[0] == 169 && b[1] == 254) // link-local, with the cloud metadata service at 169.254.169.254
          || (b[0] == 172 && (b[1] & 0xF0) == 16) // private
          || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2) // IETF protocol assignments, TEST-NET-1
          || (b[0] == 192 && b[1] == 88 && b[2] == 99) // 6to4 relays
          || (b[0] == 192 && b[1] == 168) // private
          || (b[0] == 198 && (b[1] & 0xFE) == 18) // benchmarking
          || (b[0] == 198 && b[1] == 51 && b[2] == 100) // TEST-NET-2
          || (b[0] == 203 && b[1] == 0 && b[2] == 113) // TEST-NET-3
          || b[0] >= 224); // multicast, reserved and broadcast

    private static bool IsPublicV6(ReadOnlySpan<byte> b)
    {
        // NAT64 (64:ff9b::/96) reaches an IPv4 address through a translator: the IPv4 address decides.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b[4..12].IndexOfAnyExcept((byte)0) < 0)
        {
            return IsPublicV4(b[12..16]);
        }

        // Only global unicast (2000::/3) can be public: not ::, ::1, IPv4-compatible, unique local (fc00::/7),
        // link-local (fe80::/10), multicast (ff00::/8) or anything else.
        if ((b[0] & 0xE0) != 0x20)
        {
            return false;
        }

        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
        {
            return false; // Teredo, which hides an IPv4 address
        }

        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8)
        {
            return false; // documentation
        }

        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && (b[3] & 0xF0) == 0x10)
        {
            return false; // ORCHIDv2 and other IETF assignments in 2001:10::/28
        }

        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicV4(b[2..6]); // 6to4 carries an IPv4 address
        }

        return true;
    }

    private static string Normalize(string host)
    {
        var trimmed = host.Trim().TrimEnd('.');
        return trimmed.StartsWith('[') && trimmed.EndsWith(']') ? trimmed[1..^1] : trimmed;
    }
}
