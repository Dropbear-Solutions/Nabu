using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Webhooks;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): the settings as the traps ask them on every request: is this address a decoy, is this account
/// planted, may this visitor be blocked at all. The lists are read once, at start-up.
/// </summary>
public sealed class HoneyTrapRules
{
    private readonly HoneyTrapOptions _options;
    private readonly DecoyAddresses _addresses;
    private readonly HashSet<string> _accounts;
    private readonly HashSet<string> _neverUsers;
    private readonly List<IPNetwork> _neverNetworks;
    private readonly List<byte[]> _tokens;
    private readonly HashSet<Guid> _guides;

    public HoneyTrapRules(IOptions<HoneyTrapOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _addresses = new DecoyAddresses([.. _options.DecoyAddresses.UseBuiltIn ? DecoyAddresses.BuiltIn : [], .. _options.DecoyAddresses.Paths]);
        _accounts = Trimmed(_options.DecoyAccounts.Emails);
        _neverUsers = Trimmed(_options.NeverBlockUsers);
        _neverNetworks = [.. _options.Enabled ? _options.NeverBlockAddresses.Select(ToNetwork) : []];
        _tokens = [.. _options.DecoyTokens.Tokens.Select(t => Hash(t.Trim()))];
        _guides = [.. _options.DecoyGuides.Ids];
    }

    /// <summary>The switch for all of it (<c>HoneyTraps:Enabled</c>).</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>Whether <paramref name="trap"/> is set, with bait for the traps that need the operator to plant some.</summary>
    public bool IsSet(HoneyTrapKind trap) => _options.IsOn(trap) && trap switch
    {
        HoneyTrapKind.DecoyAddress => _options.DecoyAddresses.UseBuiltIn || _options.DecoyAddresses.Paths.Count > 0,
        HoneyTrapKind.DecoyAccount => _accounts.Count > 0,
        HoneyTrapKind.DecoyToken => _tokens.Count > 0,
        HoneyTrapKind.DecoyGuide => _guides.Count > 0,
        _ => true,
    };

    /// <summary>Whether <paramref name="path"/>, which nothing in Nabu answers, is bait.</summary>
    public bool IsDecoyAddress(string? path) => IsSet(HoneyTrapKind.DecoyAddress) && _addresses.Contains(path);

    /// <summary>Whether <paramref name="email"/> is a planted account. The caller has found no account with that address.</summary>
    public bool IsDecoyAccount(string? email) => IsSet(HoneyTrapKind.DecoyAccount) && email is not null && _accounts.Contains(email.Trim());

    /// <summary>Whether <paramref name="token"/> is a planted token. The caller has found that it is not a real one.</summary>
    public bool IsDecoyToken(string? token)
    {
        if (!IsSet(HoneyTrapKind.DecoyToken) || token is null)
        {
            return false;
        }

        var hash = Hash(token);
        return _tokens.Any(t => CryptographicOperations.FixedTimeEquals(t, hash));
    }

    /// <summary>Whether <paramref name="itemId"/> is a planted guide or page.</summary>
    public bool IsDecoyGuide(Guid itemId) => IsSet(HoneyTrapKind.DecoyGuide) && _guides.Contains(itemId);

    /// <summary>Whether the account with <paramref name="email"/> is reported but never blocked.</summary>
    public bool NeverBlocksUser(string? email) => email is not null && _neverUsers.Contains(email);

    /// <summary>Whether <paramref name="address"/> is reported but never blocked.</summary>
    public bool NeverBlocksAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var visitor = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return _neverNetworks.Any(network => network.Contains(visitor));
    }

    /// <summary>
    /// Whether <paramref name="address"/> is not a visitor's from the internet: this machine's, on a private network or not
    /// one machine's at all. Such an address is most likely a proxy in front of Nabu that does not say who the visitor is,
    /// and blocking it would shut everybody out; Cloudflare could not block it either.
    /// </summary>
    public static bool IsLocal(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || WebhookAddresses.IsPrivateNetwork(address))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.Equals(IPAddress.IPv6Any)
            : bytes[0] == 0 || (bytes[0] == 169 && bytes[1] == 254) || bytes[0] >= 224;
    }

    private static IPNetwork ToNetwork(string text)
    {
        text = text.Trim();
        return IPNetwork.TryParse(text, out var network) ? network
            : IPAddress.Parse(text) is var address && address.AddressFamily == AddressFamily.InterNetworkV6 ? new IPNetwork(address, 128)
            : new IPNetwork(address, 32);
    }

    private static HashSet<string> Trimmed(IEnumerable<string> values) => new(values.Select(v => v.Trim()), StringComparer.OrdinalIgnoreCase);

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
