using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Nabu.Recorder.Core.Properties;

namespace Nabu.Recorder.Core.Upload;

/// <summary>
/// DSK-06 (RFC 8252 section 7.3, ADR 0068): receives the sign-in answer on <c>http://127.0.0.1:{port}/</c>, a port the
/// operating system picks, so nothing needs registering and no administrator rights are needed. It answers the
/// browser with a short page and hands the full redirect address, with its code and state, to the OpenID Connect
/// client, which checks the state and redeems the code with its PKCE verifier. Requests for other paths (the browser's
/// favicon) get 404; only the loopback address is listened on.
/// </summary>
public sealed class LoopbackReceiver : IDisposable
{
    private const int MaxRequestBytes = 16 * 1024;


    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public LoopbackReceiver()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public int Port { get; }

    public Uri RedirectUri => SignInSettings.RedirectUri(Port);

    /// <summary>Waits for the browser to come back with a query (a code, or an error), and returns the address it asked for.</summary>
    public async Task<Uri> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = client.GetStream();
            var target = await ReadTargetAsync(stream, cancellationToken);
            if (target is not null && target.StartsWith("/?", StringComparison.Ordinal))
            {
                await RespondAsync(stream, "200 OK", Page(), cancellationToken);
                return new Uri(RedirectUri, target);
            }

            await RespondAsync(stream, "404 Not Found", string.Empty, cancellationToken);
        }
    }

    public void Dispose() => _listener.Dispose();

    /// <summary>The request target of a GET, from its request line: <c>GET /?code=…&amp;state=… HTTP/1.1</c>.</summary>
    private static async Task<string?> ReadTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var read = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (read < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token);
                if (count == 0)
                {
                    break;
                }

                read += count;
                if (buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8) >= 0)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var text = Encoding.ASCII.GetString(buffer, 0, read);
        var line = text.Split("\r\n", 2)[0].Split(' ');
        return line.Length == 3 && line[0] == "GET" && line[2].StartsWith("HTTP/1.", StringComparison.Ordinal) ? line[1] : null;
    }

    /// <summary>L10N-01: the page in the language of the recorder's texts; every text is encoded.</summary>
    internal static string Page()
    {
        var language = CultureInfo.CurrentUICulture.Name is { Length: > 0 } name ? name : "en";
        return "<!DOCTYPE html><html lang=\"" + WebUtility.HtmlEncode(language) + "\"><head><meta charset=\"utf-8\"><title>"
            + WebUtility.HtmlEncode(Strings.SignInPageTitle) + "</title></head>"
            + "<body style=\"font-family:system-ui,sans-serif;margin:3rem\"><h1>" + WebUtility.HtmlEncode(Strings.SignInPageHeading) + "</h1>"
            + "<p>" + WebUtility.HtmlEncode(Strings.SignInPageText) + "</p></body></html>";
    }

    private static async Task RespondAsync(NetworkStream stream, string status, string body, CancellationToken cancellationToken)
    {
        var content = Encoding.UTF8.GetBytes(body);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {content.Length}\r\n"
            + "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'\r\n"
            + "Connection: close\r\n\r\n");
        await stream.WriteAsync(head, cancellationToken);
        await stream.WriteAsync(content, cancellationToken);
    }
}
