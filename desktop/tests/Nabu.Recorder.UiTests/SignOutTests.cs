using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Nabu.Recorder.Windows.SignIn;

namespace Nabu.Recorder.UiTests;

/// <summary>
/// DSK-06, NFR-09 (ASVS session termination): signing out forgets the tokens kept with DPAPI and revokes the refresh
/// token at the server's revocation endpoint, as the browser extension does. Windows only (DPAPI), but no desktop is
/// needed; a small server on a loopback port stands in for Nabu's discovery document and revocation endpoint.
/// </summary>
[Trait("Category", "Desktop")]
public sealed class SignOutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nabu-signout-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Signing_out_revokes_the_refresh_token_on_the_server_and_forgets_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only on Windows.");
        using var server = new FakeNabu();
        var store = new TokenStore(_root);
        store.Save(server.Address, "refresh-1");
        using var signIn = new OidcSignIn(store, NullLoggerFactory.Instance);

        var ended = await signIn.SignOutAsync(server.Address, TestContext.Current.CancellationToken);

        ended.Should().BeTrue();
        store.Load(server.Address).Should().BeNull();
        signIn.IsSignedIn(server.Address).Should().BeFalse();
        var revocation = server.Requests.Should().ContainSingle(r => r.StartsWith("POST /connect/revoke ", StringComparison.Ordinal)).Which;
        var form = revocation[(revocation.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        form.Split('&').Should().Contain(["token=refresh-1", "token_type_hint=refresh_token", "client_id=nabu-desktop"]);
    }

    [Fact]
    public async Task Signing_out_without_a_network_still_forgets_the_tokens_and_says_the_session_was_not_ended()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only on Windows.");
        Uri nowhere;
        using (var closed = new TcpListener(IPAddress.Loopback, 0))
        {
            closed.Start();
            nowhere = new Uri($"http://127.0.0.1:{((IPEndPoint)closed.LocalEndpoint).Port}/");
        }

        var store = new TokenStore(_root);
        store.Save(nowhere, "refresh-1");
        using var signIn = new OidcSignIn(store, NullLoggerFactory.Instance);

        var ended = await signIn.SignOutAsync(nowhere, TestContext.Current.CancellationToken);

        ended.Should().BeFalse("the server could not be told");
        store.Load(nowhere).Should().BeNull("the tokens are forgotten all the same");
    }

    /// <summary>Answers the discovery document, an empty key set and the revocation endpoint, and keeps each request.</summary>
    private sealed class FakeNabu : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;

        public FakeNabu()
        {
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _serving = Task.Run(ServeAsync);
        }

        public Uri Address { get; }

        public List<string> Requests { get; } = [];

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                _serving.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // Stopped while waiting for a request.
            }

            _stop.Dispose();
        }

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                var request = await ReadAsync(stream);
                lock (Requests)
                {
                    Requests.Add(request);
                }

                var path = request.Split(' ')[1];
                var body = path switch
                {
                    "/.well-known/openid-configuration" => $$"""
                        {"issuer":"{{Address.AbsoluteUri}}","authorization_endpoint":"{{Address}}connect/authorize","token_endpoint":"{{Address}}connect/token","revocation_endpoint":"{{Address}}connect/revoke","jwks_uri":"{{Address}}.well-known/jwks"}
                        """,
                    "/.well-known/jwks" => """{"keys":[]}""",
                    _ => "",
                };
                var answer = Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                await stream.WriteAsync(answer, _stop.Token);
            }
        }

        /// <summary>The request line, headers and body (as long as its Content-Length says).</summary>
        private async Task<string> ReadAsync(NetworkStream stream)
        {
            var bytes = new List<byte>();
            var buffer = new byte[4096];
            var length = -1;
            while (true)
            {
                var text = Encoding.UTF8.GetString([.. bytes]);
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0)
                {
                    if (length < 0)
                    {
                        var header = text[..end].Split("\r\n").FirstOrDefault(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                        length = header is null ? 0 : int.Parse(header["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    }

                    if (bytes.Count >= end + 4 + length)
                    {
                        return text;
                    }
                }

                var read = await stream.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                {
                    return text;
                }

                bytes.AddRange(buffer.AsSpan(0, read).ToArray());
            }
        }
    }
}
