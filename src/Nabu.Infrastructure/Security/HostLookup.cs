using System.Net;
using System.Net.Sockets;

namespace Nabu.Infrastructure.Security;

/// <summary>
/// SSRF defence (EXT-03, ADR 0065): looks up a host name when someone saves an address, so a name that points only at
/// private addresses is refused at once. The connection is still checked again when it is opened
/// (<see cref="GuardedConnections"/>), because DNS can change.
/// </summary>
public interface IHostLookup
{
    /// <summary>The addresses <paramref name="host"/> has now, or null when it cannot be looked up (in time).</summary>
    Task<IPAddress[]?> FindAsync(string host, CancellationToken cancellationToken);
}

/// <summary>Looks names up with the system resolver, giving up after a few seconds.</summary>
public sealed class DnsHostLookup : IHostLookup
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public async Task<IPAddress[]?> FindAsync(string host, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            return await Dns.GetHostAddressesAsync(host, timeout.Token);
        }
        catch (SocketException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
