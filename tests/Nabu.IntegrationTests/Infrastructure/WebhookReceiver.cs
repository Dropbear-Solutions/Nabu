using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>A message a <see cref="WebhookReceiver"/> got.</summary>
public sealed record ReceivedWebhook(string Path, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : string.Empty;

    /// <summary>
    /// Whether one of its signatures is the Standard Webhooks signature with <paramref name="secret"/>, worked out here
    /// independently of Nabu's code: base64 HMAC-SHA256 of "{webhook-id}.{webhook-timestamp}.{body}" under the key.
    /// </summary>
    public bool IsSignedWith(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var signed = Encoding.UTF8.GetBytes($"{Header("webhook-id")}.{Header("webhook-timestamp")}.{Body}");
        var expected = "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed));
        return Header("webhook-signature").Split(' ').Contains(expected);
    }

    /// <summary>
    /// EXT-03: whether <c>X-Nabu-Signature</c> (<c>t=&lt;unix seconds&gt;,v1=&lt;hex&gt;[,v1=...]</c>) holds the
    /// lower-case hex HMAC-SHA256 of "{t}.{body}" under <paramref name="secret"/>'s key, worked out here as a receiver
    /// would, with <c>t</c> a whole number equal to the message's <c>webhook-timestamp</c>.
    /// </summary>
    public bool IsNabuSignedWith(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var parts = Header("x-nabu-signature").Split(',');
        var t = parts.FirstOrDefault(p => p.StartsWith("t=", StringComparison.Ordinal))?[2..];
        if (t is null || !long.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _) || t != Header("webhook-timestamp"))
        {
            return false;
        }

        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{t}.{Body}")));
        return parts.Where(p => p.StartsWith("v1=", StringComparison.Ordinal))
            .Any(p => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(p[3..]), Encoding.ASCII.GetBytes(expected)));
    }
}

/// <summary>
/// EXT-03 (ADR 0065): a real HTTP server on 127.0.0.1 that webhooks can be pointed at in tests. It keeps every message
/// and answers 200, or the status set for the message's path; <c>/redirect</c> answers 302 to <c>/ok</c>.
/// </summary>
public sealed class WebhookReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;

    private WebhookReceiver(WebApplication app) => _app = app;

    public ConcurrentQueue<ReceivedWebhook> Received { get; } = new();

    /// <summary>The status to answer per path (200 for any other).</summary>
    public ConcurrentDictionary<string, int> StatusOf { get; } = new(StringComparer.Ordinal);

    /// <summary>The receiver's address, such as <c>http://127.0.0.1:41234</c>.</summary>
    public string BaseUrl { get; private set; } = string.Empty;

    public string Url(string path) => BaseUrl + path;

    public int Port => new Uri(BaseUrl).Port;

    /// <summary>The messages that came to <paramref name="path"/>, oldest first.</summary>
    public IReadOnlyList<ReceivedWebhook> At(string path) => [.. Received.Where(r => r.Path == path)];

    public static async Task<WebhookReceiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var receiver = new WebhookReceiver(app);
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var headers = context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString(), StringComparer.Ordinal);
            var path = context.Request.Path.Value ?? "/";
            receiver.Received.Enqueue(new ReceivedWebhook(path, headers, body));
            if (path == "/redirect")
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = receiver.Url("/ok");
                return;
            }

            context.Response.StatusCode = receiver.StatusOf.GetValueOrDefault(path, StatusCodes.Status200OK);
        });
        await app.StartAsync();
        receiver.BaseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        return receiver;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
