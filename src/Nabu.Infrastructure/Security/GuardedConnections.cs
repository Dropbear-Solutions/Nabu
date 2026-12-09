using System.Net;
using System.Net.Sockets;

namespace Nabu.Infrastructure.Security;

/// <summary>
/// SSRF defence for addresses people type in (ADR 0065 for webhooks, ADR 0062 for a workspace's AI endpoint): an HTTP
/// handler that checks the address each connection is opened to, after the name is looked up, so a name that later
/// points somewhere else (DNS rebinding) gains nothing. No proxy (it would do the looking up) and no redirects.
/// </summary>
public static class GuardedConnections
{
    /// <param name="allows">Whether a connection to an address found for a host may be opened.</param>
    /// <param name="refuse">The exception for a host with no address it may connect to.</param>
    public static SocketsHttpHandler CreateHandler(Func<string, IPAddress, bool> allows, Func<string, Exception> refuse)
    {
        ArgumentNullException.ThrowIfNull(allows);
        ArgumentNullException.ThrowIfNull(refuse);
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                IPAddress[] found = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, cancellationToken);
                var allowed = found.Where(a => allows(host, a)).ToList();
                if (allowed.Count == 0)
                {
                    throw refuse(host);
                }

                SocketException? last = null;
                foreach (var address in allowed)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException ex)
                    {
                        socket.Dispose();
                        last = ex;
                    }
                }

                throw last!;
            },
        };
    }
}
