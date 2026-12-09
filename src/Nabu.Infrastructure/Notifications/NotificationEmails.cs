using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.Permissions;

namespace Nabu.Infrastructure.Notifications;

/// <summary>
/// COL-06 (ADR 0041): notification emails, in the look of the other emails (<c>EmailTemplates</c>): one notification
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
        var email = new Writer(view.Text, view.Text);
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
        var email = new Writer(subject, l["Your daily summary"]);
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

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    /// <summary>Writes the HTML and the plain text of an email side by side.</summary>
    private sealed class Writer
    {
        private const string Muted = "font-size:13px;color:#59636e";

        private readonly StringBuilder _html = new();
        private readonly StringBuilder _text = new();
        private readonly string _subject;

        public Writer(string subject, string heading)
        {
            _subject = subject;
            _html.Append("<!DOCTYPE html><html lang=\"").Append(Encode(CultureInfo.CurrentUICulture.Name)).Append("\"><head><meta charset=\"utf-8\"><title>")
                .Append(Encode(subject))
                .Append("</title></head><body style=\"margin:0;padding:24px;background:#f6f7f9;font-family:Segoe UI,Helvetica,Arial,sans-serif;color:#1f2328\">")
                .Append("<div style=\"max-width:560px;margin:0 auto;background:#ffffff;border-radius:8px;padding:32px\">")
                .Append("<h1 style=\"font-size:20px;margin:0 0 16px\">").Append(Encode(heading)).Append("</h1>");
            _text.AppendLine(heading).AppendLine();
        }

        public void Paragraph(string text)
        {
            _html.Append("<p style=\"font-size:15px;line-height:1.5;margin:0 0 16px\">").Append(Encode(text)).Append("</p>");
            _text.AppendLine(text).AppendLine();
        }

        public void Small(string text)
        {
            _html.Append("<p style=\"").Append(Muted).Append(";margin:0 0 16px\">").Append(Encode(text)).Append("</p>");
            _text.AppendLine(text).AppendLine();
        }

        /// <summary>A comment's text, set off from the rest; its line breaks are kept.</summary>
        public void Quote(string text)
        {
            _html.Append("<blockquote style=\"margin:0 0 16px;padding:8px 12px;border-left:3px solid #d1d9e0;color:#1f2328;font-size:15px;line-height:1.5\">")
                .Append(Lines(text))
                .Append("</blockquote>");
            foreach (var line in text.Split('\n'))
            {
                _text.Append("> ").AppendLine(line);
            }

            _text.AppendLine();
        }

        public void StartList() => _html.Append("<ul style=\"list-style:none;padding:0;margin:0 0 16px\">");

        public void EndList() => _html.Append("</ul>");

        /// <summary>One notification of a digest: what happened (a link when it can be opened), when, and the comment's text.</summary>
        public void Item(string text, Uri? link, string when, string? excerpt)
        {
            _html.Append("<li style=\"padding:12px 0;border-top:1px solid #d1d9e0\">");
            if (link is null)
            {
                _html.Append("<span style=\"font-size:15px\">").Append(Encode(text)).Append("</span>");
            }
            else
            {
                _html.Append("<a href=\"").Append(Encode(link.AbsoluteUri)).Append("\" style=\"font-size:15px;color:#0d6efd\">").Append(Encode(text)).Append("</a>");
            }

            _html.Append("<div style=\"").Append(Muted).Append("\">").Append(Encode(when)).Append("</div>");
            _text.Append("- ").Append(text).Append(" (").Append(when).AppendLine(")");
            if (excerpt is not null)
            {
                _html.Append("<div style=\"margin-top:4px;padding-left:8px;border-left:3px solid #d1d9e0;font-size:14px;line-height:1.5\">").Append(Lines(excerpt)).Append("</div>");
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
            var href = Encode(url.AbsoluteUri);
            _html.Append("<p style=\"margin:24px 0\"><a href=\"").Append(href)
                .Append("\" style=\"background:#0d6efd;color:#ffffff;text-decoration:none;padding:10px 18px;border-radius:6px;display:inline-block\">")
                .Append(Encode(text)).Append("</a></p>")
                .Append("<p style=\"").Append(Muted).Append(";word-break:break-all\">").Append(Encode(fallback)).Append("<br>").Append(href).Append("</p>");
            _text.Append(text).Append(": ").AppendLine(url.AbsoluteUri).AppendLine();
        }

        /// <summary>Why the person gets the email, and the link to change it.</summary>
        public void Footer(string why, string linkText, Uri url)
        {
            _html.Append("<p style=\"").Append(Muted).Append(";margin-top:24px\">").Append(Encode(why)).Append(' ')
                .Append("<a href=\"").Append(Encode(url.AbsoluteUri)).Append("\" style=\"color:#59636e\">").Append(Encode(linkText)).Append("</a></p>");
            _text.AppendLine(why).Append(linkText).Append(": ").AppendLine(url.AbsoluteUri);
        }

        public EmailMessage Build(string to)
        {
            _html.Append("</div></body></html>");
            return new EmailMessage(to, _subject, _html.ToString(), _text.ToString());
        }

        /// <summary>Encoded text whose line breaks become <c>&lt;br&gt;</c>.</summary>
        private static string Lines(string text) => string.Join("<br>", text.Split('\n').Select(Encode));
    }
}
