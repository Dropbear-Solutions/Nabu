using System.ComponentModel.DataAnnotations;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>EXT-03 (ADR 0065): the <c>Webhooks</c> settings, the server operator's to choose (not a workspace's).</summary>
public sealed class WebhookOptions
{
    public const string SectionName = "Webhooks";

    /// <summary>
    /// Host names or addresses webhooks may reach although they are on a private, loopback or other reserved network:
    /// internal systems the operator trusts. Everything else must be on a public address (SSRF defence). <c>*</c> allows
    /// every host, for servers whose receivers are all internal; it also opens the cloud metadata address, so prefer names.
    /// </summary>
    public List<string> AllowedPrivateHosts { get; set; } = [];

    /// <summary>
    /// Lets webhooks reach every address on a private network (RFC 1918, carrier-grade NAT and IPv6 unique local
    /// addresses), for servers whose receivers are internal. Loopback and link-local addresses, where the cloud metadata
    /// service answers, still need their host in <see cref="AllowedPrivateHosts"/>. Off by default.
    /// </summary>
    public bool AllowPrivateNetworkTargets { get; set; }

    /// <summary>Allows <c>http://</c> addresses (off: https only, so messages and their signatures cannot be read on the way).</summary>
    public bool AllowHttp { get; set; }

    /// <summary>How long a try waits for the receiver's answer, in seconds.</summary>
    [Range(1, 60)]
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>How long finished deliveries (and so the webhooks' logs) are kept, in days.</summary>
    [Range(1, 365)]
    public int DeliveryRetentionDays { get; set; } = 30;

    /// <summary>
    /// Workers per server that send webhooks, and only webhooks (a job lane, NFR-08): a receiver that does not answer
    /// holds one of these for up to <see cref="TimeoutSeconds"/>, never the workers of email, exports or the outbox.
    /// </summary>
    [Range(1, 16)]
    public int Workers { get; set; } = 2;

    /// <summary>Webhooks a workspace may have.</summary>
    [Range(1, 1000)]
    public int MaxPerWorkspace { get; set; } = 20;
}
