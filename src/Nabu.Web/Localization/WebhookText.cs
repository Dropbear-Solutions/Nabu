using Microsoft.Extensions.Localization;
using Nabu.Core.Webhooks;

namespace Nabu.Web.Localization;

/// <summary>EXT-03 (ADR 0065): webhook events and delivery results as the pages word them.</summary>
public static class WebhookText
{
    /// <summary>When an event is sent.</summary>
    public static string WebhookEvent(this IStringLocalizer l, string webhookEvent)
    {
        ArgumentNullException.ThrowIfNull(l);
        return webhookEvent switch
        {
            WebhookEvents.GuideCreated => l["A guide is made, in the editor or from a recording."],
            WebhookEvents.GuideUpdated => l["A guide's title, description, tags, status or folder change, it comes back from the trash, or its steps change (once editing has paused for 10 minutes)."],
            WebhookEvents.GuidePublished => l["A guide is published."],
            WebhookEvents.GuideDeleted => l["A guide is moved to the trash."],
            WebhookEvents.PageCreated => l["A page is made."],
            WebhookEvents.PageUpdated => l["A page's title, tags, status or folder change, it comes back from the trash, or its blocks change (once editing has paused for 10 minutes)."],
            WebhookEvents.PagePublished => l["A page is published."],
            WebhookEvents.PageDeleted => l["A page is moved to the trash."],
            WebhookEvents.CommentAdded => l["Someone comments on a guide or a page."],
            WebhookEvents.Ping => l["A test message."],
            _ => webhookEvent,
        };
    }

    /// <summary>Why a try failed, or what the receiver answered.</summary>
    public static string WebhookFailure(this IStringLocalizer l, string? error, int? status)
    {
        ArgumentNullException.ThrowIfNull(l);
        return error switch
        {
            WebhookFailures.Status => l["The receiver answered {0}.", status ?? 0],
            WebhookFailures.Redirect => l["The receiver answered with a redirect ({0}), which Nabu does not follow. Use the address it points to.", status ?? 0],
            WebhookFailures.Timeout => l["The receiver did not answer in time."],
            WebhookFailures.Dns => l["The receiver's host name could not be found."],
            WebhookFailures.Connection => l["Nabu could not connect to the receiver."],
            WebhookFailures.Tls => l["The secure connection to the receiver failed: its certificate is not trusted."],
            WebhookFailures.NotPublic => l["The receiver is on a private network, which this server does not allow webhooks to reach."],
            WebhookFailures.Insecure => l["The address starts with http://, which this server does not allow: use https://."],
            WebhookFailures.TurnedOff => l["The webhook was turned off before the message was sent."],
            null => string.Empty,
            _ => error,
        };
    }
}
