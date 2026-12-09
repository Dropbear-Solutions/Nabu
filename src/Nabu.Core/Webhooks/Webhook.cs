namespace Nabu.Core.Webhooks;

/// <summary>
/// EXT-03 and INT-08 (ADR 0065): a workspace's subscription to some of its events. Nabu sends each one, signed with the
/// webhook's own key (Standard Webhooks), to <see cref="Url"/>. Made and changed by the workspace's Owners and Admins.
/// </summary>
public sealed class Webhook
{
    public const int NameMaxLength = 100;
    public const int UrlMaxLength = 2000;
    public const int EventsMaxLength = 400;

    /// <summary>The signing keys as stored: Data Protection's text, a little longer than the key.</summary>
    public const int SecretMaxLength = 500;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    /// <summary>What it is for, such as "Slack bridge".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Where events are sent: https, unless the server allows http (<c>Webhooks:AllowHttp</c>). It may hold a secret of
    /// the receiver's in its path or query, so only its host is logged or audited.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The events it receives (<see cref="WebhookEvents"/>), separated by spaces.</summary>
    public string Events { get; set; } = string.Empty;

    /// <summary>The signing key (<c>whsec_</c> and its base64), encrypted with Data Protection.</summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>
    /// The key before the last new one, encrypted. Until <see cref="PreviousSecretExpiresUtc"/> every message is signed
    /// with both, so the receiver can change keys without missing any.
    /// </summary>
    public string? PreviousSecret { get; set; }

    public DateTime? PreviousSecretExpiresUtc { get; set; }

    /// <summary>A webhook turned off is kept with its log, but sends nothing: retries waiting for it stop.</summary>
    public bool Enabled { get; set; } = true;

    public Guid? CreatedById { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }
}

/// <summary>Where a delivery is: waiting for its next try, received, or given up.</summary>
public enum WebhookDeliveryStatus
{
    Pending = 0,
    Succeeded = 1,
    Failed = 2,
}

/// <summary>
/// One event sent to one webhook, with its tries (ADR 0065): the body is kept so a retry sends the same bytes, under the
/// same <c>webhook-id</c>. Kept for <c>Webhooks:DeliveryRetentionDays</c>, as the webhook's log.
/// </summary>
public sealed class WebhookDelivery
{
    public const int EventMaxLength = 50;
    public const int ErrorMaxLength = 50;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WebhookId { get; set; }

    public Guid WorkspaceId { get; set; }

    /// <summary>The outbox message it was made from; none for a test. A webhook gets each event once.</summary>
    public Guid? EventId { get; set; }

    /// <summary>The event's name (<see cref="WebhookEvents"/>), or <see cref="WebhookEvents.Ping"/>.</summary>
    public string Event { get; set; } = string.Empty;

    /// <summary>The JSON body sent.</summary>
    public string Payload { get; set; } = "{}";

    public WebhookDeliveryStatus Status { get; set; }

    public int Attempts { get; set; }

    /// <summary>When it was made: its retries are counted from here (<see cref="WebhookRetries"/>).</summary>
    public DateTime CreatedUtc { get; set; }

    public DateTime? NextAttemptUtc { get; set; }

    public DateTime? LastAttemptUtc { get; set; }

    /// <summary>The HTTP status of the last answer, when there was one.</summary>
    public int? ResponseStatus { get; set; }

    /// <summary>Why the last try failed (<see cref="WebhookFailures"/>); none after a success.</summary>
    public string? Error { get; set; }

    /// <summary>How long the last try took, in milliseconds.</summary>
    public int? DurationMs { get; set; }
}

/// <summary>EXT-03 (ADR 0065): the events a webhook can receive, in the order the pages list them.</summary>
public static class WebhookEvents
{
    public const string GuideCreated = "guide.created";
    public const string GuideUpdated = "guide.updated";
    public const string GuidePublished = "guide.published";
    public const string GuideDeleted = "guide.deleted";

    /// <summary>EXT-03 for pages (ADR 0074): the guides' four events, about a page.</summary>
    public const string PageCreated = "page.created";
    public const string PageUpdated = "page.updated";
    public const string PagePublished = "page.published";
    public const string PageDeleted = "page.deleted";

    /// <summary>A comment on a guide or (ADR 0074) on a page.</summary>
    public const string CommentAdded = "comment.added";

    /// <summary>The test message sent from the webhook's page or the API; every webhook gets it when asked.</summary>
    public const string Ping = "ping";

    public static IReadOnlyList<string> All { get; } = [GuideCreated, GuideUpdated, GuidePublished, GuideDeleted, PageCreated, PageUpdated, PagePublished, PageDeleted, CommentAdded];

    /// <summary>The known events among <paramref name="events"/>, each once, in the order of <see cref="All"/>.</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string?>? events)
    {
        var chosen = (events ?? []).Select(e => e?.Trim()).ToHashSet(StringComparer.Ordinal);
        return [.. All.Where(chosen.Contains)];
    }

    /// <summary>The events as stored: names separated by spaces.</summary>
    public static string Join(IEnumerable<string> events) => string.Join(' ', events);

    /// <summary>The known events of a stored value.</summary>
    public static IReadOnlyList<string> Split(string? stored) => Normalize((stored ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Why a try failed, as the log and the API show it.</summary>
public static class WebhookFailures
{
    /// <summary>The receiver answered with a status other than 2xx (its status is kept).</summary>
    public const string Status = "status";

    /// <summary>The receiver answered with a redirect, which is not followed.</summary>
    public const string Redirect = "redirect";

    /// <summary>No answer in time.</summary>
    public const string Timeout = "timeout";

    /// <summary>The host's name could not be looked up.</summary>
    public const string Dns = "dns";

    /// <summary>The connection was refused or lost.</summary>
    public const string Connection = "connection";

    /// <summary>The receiver's certificate was not trusted, or the secure connection failed.</summary>
    public const string Tls = "tls";

    /// <summary>The host is on a private or reserved network the server does not allow (SSRF defence).</summary>
    public const string NotPublic = "not-public";

    /// <summary>The address is http://, which the server does not allow (any more): <c>Webhooks:AllowHttp</c>.</summary>
    public const string Insecure = "insecure";

    /// <summary>The webhook was turned off before the try was due.</summary>
    public const string TurnedOff = "turned-off";
}

/// <summary>
/// ADR 0065: when a failed delivery is tried again, counted from when it was made: after 1 minute, 5 minutes, 30 minutes,
/// 2, 6, 12 and 24 hours; eight tries in all. A test is tried once.
/// </summary>
public static class WebhookRetries
{
    public static IReadOnlyList<TimeSpan> Schedule { get; } =
    [
        TimeSpan.Zero,
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
        TimeSpan.FromHours(6),
        TimeSpan.FromHours(12),
        TimeSpan.FromHours(24),
    ];

    /// <summary>Tries in all, the first included.</summary>
    public static int MaxAttempts => Schedule.Count;

    /// <summary>The shortest wait between two tries, so a backlog does not send a delivery's retries all at once.</summary>
    public static readonly TimeSpan MinimumGap = TimeSpan.FromMinutes(1);

    /// <summary>When to try again after <paramref name="attemptsMade"/> tries, or null when there are none left.</summary>
    public static DateTime? NextAttemptUtc(DateTime createdUtc, int attemptsMade, DateTime nowUtc)
    {
        if (attemptsMade < 1 || attemptsMade >= Schedule.Count)
        {
            return null;
        }

        var due = createdUtc + Schedule[attemptsMade];
        var earliest = nowUtc + MinimumGap;
        return due > earliest ? due : earliest;
    }
}
