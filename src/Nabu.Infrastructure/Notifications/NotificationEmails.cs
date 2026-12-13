using System.Globalization;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Email;

namespace Nabu.Infrastructure.Notifications;

/// <summary>
/// COL-06 (ADR 0041): notification emails, in the look of the other emails (<see cref="EmailLayout"/>): one notification
/// emailed at once, and the daily digest. Every value is HTML-encoded. Every email ends with a "Manage notifications"
/// link to the notifications page. L10N-06: the caller renders in the recipient's culture
/// (<c>using (CultureScope.For(culture))</c>), and times are shown in the recipient's time zone, which is named.
/// </summary>
internal static class NotificationEmails
{
    /// <summary>The most notifications a digest lists; it says how many more there are.</summary>
    public const int DigestMaxItems = 50;

    /// <summary>One notification, emailed at once. <paramref name="link"/> opens its item (the comment, for comments).</summary>
    public static EmailMessage Single(IStringLocalizer l, string to, NotificationView view, Uri link, Uri manage)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(view);
        var email = new Writer(l, view.Text, view.Text);
        if (view.Excerpt is { } excerpt)
        {
            email.Quote(excerpt);
        }

        if (view.Type == Core.Notifications.NotificationTypes.AccessGranted)
        {
            email.Paragraph(l["You can now open it in Nabu."]);
        }
        else if (view.Type == Core.Notifications.NotificationTypes.OwnershipTransferred)
        {
            email.Paragraph(l["You are its owner now: you can edit it, share it, move it and delete it."]);
        }
        else if (view.Type == Core.Notifications.NotificationTypes.ReviewRequested)
        {
            email.Paragraph(l["Its readers get this version once enough reviewers approve it. Open the review to approve it or ask for changes."]);
        }

        email.Button(
            NotificationService.IsAboutComment(view.Type) && view.CommentId is not null
                ? l["Open the comment"]
                : Core.Notifications.NotificationTypes.IsAboutReview(view.Type) ? l["Open the review"]
                : view.ItemType switch
                {
                    ItemType.Folder => l["Open the folder"],
                    ItemType.Page => l["Open the page"],
                    _ => l["Open the guide"],
                },
            link,
            l["If the button does not work, copy this link into your browser:"]);
        email.Footer(l["You get this email because of your notification settings."], l["Manage notifications"], manage);
        return email.Build(to);
    }

    /// <summary>
    /// The daily digest: what happened that the person has not been emailed about, oldest first, at most
    /// <see cref="DigestMaxItems"/>. <paramref name="absolute"/> turns a notification's link into a full address.
    /// </summary>
    public static EmailMessage Digest(
        IStringLocalizer l,
        string to,
        IReadOnlyList<NotificationView> views,
        string? timeZone,
        Func<string, Uri> absolute,
        Uri list,
        Uri manage)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(views);
        ArgumentNullException.ThrowIfNull(absolute);
        var subject = views.Count == 1 ? l["1 new notification on Nabu"].Value : l["{0} new notifications on Nabu", views.Count].Value;
        var email = new Writer(l, subject, l["Your daily summary"]);
        email.Paragraph(l["Here is what happened on Nabu since we last emailed you."]);
        var (zone, zoneName) = Zone(timeZone);
        email.StartList();
        foreach (var view in views.Take(DigestMaxItems))
        {
            var local = zone is null ? view.CreatedUtc : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(view.CreatedUtc, DateTimeKind.Utc), zone);
            email.Item(view.Text, view.Url is { } url ? absolute(url) : null, local.ToString("g", CultureInfo.CurrentCulture), view.Excerpt);
        }

        email.EndList();
        if (views.Count > DigestMaxItems)
        {
            email.Paragraph(l["And {0} more. Open your notifications to see them all.", views.Count - DigestMaxItems]);
        }

        email.Small(l["Times are in {0}.", zoneName]);
        email.Button(l["Open your notifications"], list, l["If the button does not work, copy this link into your browser:"]);
        email.Footer(l["You get this summary once a day because of your notification settings."], l["Manage notifications"], manage);
        return email.Build(to);
    }

    /// <summary>The recipient's time zone (an IANA ID; UTC when missing or unknown) and its name as the profile lists it.</summary>
    private static (TimeZoneInfo? Zone, string Name) Zone(string? timeZone) =>
        !string.IsNullOrEmpty(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone)
            ? (zone, timeZone.Replace('_', ' '))
            : (null, "UTC");

    private static string Encode(string text) => EmailLayout.Encode(text);

    /// <summary>Writes the HTML and the plain text of an email side by side, in the shared look (<see cref="EmailLayout"/>).</summary>
    private sealed class Writer(IStringLocalizer l, string subject, string heading)
    {
        private const string Quoted = "border-left:3px solid #C7D2FE";

        private readonly StringBuilder _html = new();
        private readonly StringBuilder _text = new StringBuilder().AppendLine(heading).AppendLine();
        private string? _preview;
        private string? _footer;

        public void Paragraph(string text)
        {
            _preview ??= text;
            EmailLayout.Paragraph(_html, text);
            _text.AppendLine(text).AppendLine();
        }

        public void Small(string text)
        {
            EmailLayout.Small(_html, text);
            _text.AppendLine(text).AppendLine();
        }

        /// <summary>A comment's text, set off from the rest; its line breaks are kept.</summary>
        public void Quote(string text)
        {
            _preview ??= text;
            _html.Append("<blockquote style=\"").Append(EmailLayout.Font).Append(";margin:0 0 16px;padding:10px 14px;").Append(Quoted)
                .Append(";background-color:#F6F7FB;color:").Append(EmailLayout.Text).Append(";font-size:15px;line-height:24px\">")
                .Append(Lines(text))
                .Append("</blockquote>");
            foreach (var line in text.Split('\n'))
            {
                _text.Append("> ").AppendLine(line);
            }

            _text.AppendLine();
        }

        public void StartList() => _html.Append("<ul style=\"list-style:none;padding:0;margin:0 0 16px;border-bottom:1px solid ").Append(EmailLayout.Rule).Append("\">");

        public void EndList() => _html.Append("</ul>");

        /// <summary>One notification of a digest: what happened (a link when it can be opened), when, and the comment's text.</summary>
        public void Item(string text, Uri? link, string when, string? excerpt)
        {
            _html.Append("<li style=\"").Append(EmailLayout.Font).Append(";padding:12px 0;border-top:1px solid ").Append(EmailLayout.Rule).Append("\">");
            if (link is null)
            {
                _html.Append("<span style=\"font-size:15px;line-height:22px;color:").Append(EmailLayout.Text).Append("\">").Append(Encode(text)).Append("</span>");
            }
            else
            {
                _html.Append("<a href=\"").Append(Encode(link.AbsoluteUri)).Append("\" style=\"font-size:15px;line-height:22px;font-weight:600;")
                    .Append(EmailLayout.LinkStyle).Append("\">").Append(Encode(text)).Append("</a>");
            }

            _html.Append("<div style=\"font-size:13px;line-height:20px;color:").Append(EmailLayout.Muted).Append("\">").Append(Encode(when)).Append("</div>");
            _text.Append("- ").Append(text).Append(" (").Append(when).AppendLine(")");
            if (excerpt is not null)
            {
                _html.Append("<div style=\"margin-top:6px;padding:4px 0 4px 10px;").Append(Quoted).Append(";font-size:14px;line-height:21px;color:").Append(EmailLayout.Text).Append("\">")
                    .Append(Lines(excerpt)).Append("</div>");
                foreach (var line in excerpt.Split('\n'))
                {
                    _text.Append("  > ").AppendLine(line);
                }
            }

            _html.Append("</li>");
            if (link is not null)
            {
                _text.Append("  ").AppendLine(link.AbsoluteUri);
            }

            _text.AppendLine();
        }

        public void Button(string text, Uri url, string fallback)
        {
            EmailLayout.Button(_html, text, url, fallback);
            _text.Append(text).Append(": ").AppendLine(url.AbsoluteUri).AppendLine();
        }

        /// <summary>Why the person gets the email, and the link to change it, under the message.</summary>
        public void Footer(string why, string linkText, Uri url)
        {
            _footer = Encode(why) + " <a href=\"" + Encode(url.AbsoluteUri) + "\" style=\"color:" + EmailLayout.Muted + ";text-decoration:underline\">" + Encode(linkText) + "</a>";
            _text.AppendLine(why).Append(linkText).Append(": ").AppendLine(url.AbsoluteUri);
        }

        public EmailMessage Build(string to)
        {
            EmailLayout.TextFooter(l, _text);
            return new EmailMessage(to, subject, EmailLayout.Document(l, subject, heading, _preview, _html.ToString(), _footer), _text.ToString());
        }

        /// <summary>Encoded text whose line breaks become <c>&lt;br&gt;</c>.</summary>
        private static string Lines(string text) => string.Join("<br>", text.Split('\n').Select(Encode));
    }
}
