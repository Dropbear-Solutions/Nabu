using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Extensions.Options;
using Nabu.Core.Webhooks;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>What one try of a delivery came to.</summary>
public sealed record WebhookAttempt(bool Succeeded, int? Status, string? Error, int DurationMs);

/// <summary>
/// EXT-03 (ADR 0065): sends one try of a delivery. The HTTP client opens connections only to addresses
/// <see cref="WebhookAddresses"/> allows, checked on the address it connects to; it uses no proxy, follows no redirect,
/// waits <see cref="WebhookOptions.TimeoutSeconds"/> at most and reads no more than the status of the answer. It never
/// throws for the receiver's failures: they are the answer.
/// </summary>
public sealed class WebhookSender(IHttpClientFactory clients, WebhookSecrets secrets, IOptionsMonitor<WebhookOptions> options, TimeProvider time)
{
    /// <summary>The named HTTP client: logging and tracing of its requests are off, because the address may hold a secret.</summary>
    public const string ClientName = "Nabu.Webhooks";

    /// <summary>Marks the requests of webhooks, so tracing can leave them out.</summary>
    public static readonly HttpRequestOptionsKey<bool> WebhookRequest = new("Nabu.Webhook");

    public async Task<WebhookAttempt> SendAsync(Webhook webhook, WebhookDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        ArgumentNullException.ThrowIfNull(delivery);
        if (!Uri.TryCreate(webhook.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            return new WebhookAttempt(false, null, WebhookFailures.Connection, 0);
        }

        if (url.Scheme == Uri.UriSchemeHttp && !options.CurrentValue.AllowHttp)
        {
            // The operator's setting applies when a message is sent, not only when the webhook was saved.
            return new WebhookAttempt(false, null, WebhookFailures.Insecure, 0);
        }

        var now = time.GetUtcNow();
        var timestamp = now.ToUnixTimeSeconds();
        var messageId = delivery.Id.ToString("D");
        var signatures = new List<string> { WebhookSignatures.Sign(secrets.Unprotect(webhook.Secret), messageId, timestamp, delivery.Payload) };
        if (webhook.PreviousSecret is { } previous && webhook.PreviousSecretExpiresUtc > now.UtcDateTime)
        {
            signatures.Add(WebhookSignatures.Sign(secrets.Unprotect(previous), messageId, timestamp, delivery.Payload));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(delivery.Payload, Encoding.UTF8, "application/json"),
        };
        request.Options.Set(WebhookRequest, true);
        request.Headers.Add("webhook-id", messageId);
        request.Headers.Add("webhook-timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("webhook-signature", string.Join(' ', signatures));
        request.Headers.Add("X-Nabu-Event", delivery.Event);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Nabu-Webhooks", "1.0"));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.CurrentValue.TimeoutSeconds));
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            return status switch
            {
                >= 200 and < 300 => new WebhookAttempt(true, status, null, Elapsed(watch)),
                >= 300 and < 400 => new WebhookAttempt(false, status, WebhookFailures.Redirect, Elapsed(watch)),
                _ => new WebhookAttempt(false, status, WebhookFailures.Status, Elapsed(watch)),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookAttempt(false, null, WebhookFailures.Timeout, Elapsed(watch));
        }
        catch (HttpRequestException ex)
        {
            return new WebhookAttempt(false, null, Classify(ex), Elapsed(watch));
        }
    }

    /// <summary>The handler of <see cref="ClientName"/>: no proxy, no redirects, and the SSRF check on every connection.</summary>
    public static SocketsHttpHandler CreateHandler(WebhookAddresses addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            MaxResponseHeadersLength = 64,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                IPAddress[] found = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, cancellationToken);
                var allowed = found.Where(a => addresses.Allows(host, a)).ToList();
                if (allowed.Count == 0)
                {
                    throw new WebhookAddressException(host);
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

    private static string Classify(HttpRequestException exception)
    {
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case WebhookAddressException:
                    return WebhookFailures.NotPublic;
                case AuthenticationException:
                    return WebhookFailures.Tls;
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return WebhookFailures.Dns;
            }
        }

        return WebhookFailures.Connection;
    }

    private static int Elapsed(Stopwatch watch) => (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
}

/// <summary>A webhook's host has no address it may connect to (ADR 0065).</summary>
public sealed class WebhookAddressException(string host) : IOException($"The webhook's host {host} is not on a public address.")
{
    public string Host { get; } = host;
}
