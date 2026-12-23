using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Localization;

namespace Nabu.Infrastructure.Email;

/// <summary>
/// The look every email shares (<see cref="EmailTemplates"/> and the notification emails): a white card with Nabu's
/// indigo along its top and the Nabu logo at its head, the message, and under the card why the email was sent and who
/// makes Nabu, with the Dropbear Solutions logo. It is built from tables and inline styles, which Outlook, Gmail and
/// Apple Mail all render alike, and is 600 pixels wide at most, narrower on a phone. The logos go with the email
/// (<see cref="EmailImages"/>). Every value is HTML-encoded here except <c>content</c> and <c>footer</c>, which the
/// caller has built from encoded values.
/// </summary>
internal static class EmailLayout
{
    /// <summary>Nabu's indigo, the colour of the logo's tile (the same as the extension's icons).</summary>
    public const string Indigo = "#3730A3";

    public const string Text = "#1F2328";

    public const string Muted = "#59636E";

    public const string Rule = "#E4E6EC";

    public const string Font = "font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";

    public const string ParagraphStyle = Font + ";font-size:15px;line-height:24px;color:" + Text + ";margin:0 0 16px";

    public const string SmallStyle = Font + ";font-size:13px;line-height:20px;color:" + Muted + ";margin:0 0 16px";

    public const string LinkStyle = "color:" + Indigo + ";text-decoration:underline";

    /// <summary>The name of the company that makes Nabu, which is not translated.</summary>
    public const string Maker = "Dropbear Solutions";

    private const string Page = "#F3F4F8";

    private const string Table = "role=\"presentation\" cellspacing=\"0\" cellpadding=\"0\" border=\"0\"";

    /// <summary>
    /// Invisible characters after the preview text, so the inbox shows only it and not the text of the email after it.
    /// </summary>
    private static readonly string PreviewPadding = string.Concat(Enumerable.Repeat("&#847;&#8204;&#160;", 60));

    public static string Encode(string text) => WebUtility.HtmlEncode(text);

    public static void Paragraph(StringBuilder html, string text) =>
        html.Append("<p style=\"").Append(ParagraphStyle).Append("\">").Append(Encode(text)).Append("</p>");

    public static void Small(StringBuilder html, string text) =>
        html.Append("<p style=\"").Append(SmallStyle).Append("\">").Append(Encode(text)).Append("</p>");

    /// <summary>A closing note, set apart at the foot of the message: what to do if the email was not expected, say.</summary>
    public static void Note(StringBuilder html, string text) =>
        html.Append("<p style=\"").Append(SmallStyle).Append(";margin:24px 0 16px;padding-top:16px;border-top:1px solid ").Append(Rule).Append("\">")
            .Append(Encode(text)).Append("</p>");

    /// <summary>Facts, one to a row: what each is, and its value.</summary>
    public static void Facts(StringBuilder html, IEnumerable<(string Name, string Value)> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        const string Cell = Font + ";font-size:14px;line-height:21px;padding:8px 0;border-top:1px solid " + Rule + ";text-align:left;vertical-align:top";
        html.Append("<table cellspacing=\"0\" cellpadding=\"0\" border=\"0\" width=\"100%\" style=\"margin:0 0 20px;border-collapse:collapse\">");
        foreach (var (name, value) in facts)
        {
            html.Append("<tr><th scope=\"row\" width=\"34%\" style=\"").Append(Cell).Append(";padding-right:16px;font-weight:600;color:").Append(Muted).Append("\">").Append(Encode(name)).Append("</th>")
                .Append("<td style=\"").Append(Cell).Append(";color:").Append(Text).Append(";word-break:break-word\">").Append(Encode(value)).Append("</td></tr>");
        }

        html.Append("</table>");
    }

    /// <summary>A command to type, as it is.</summary>
    public static void Command(StringBuilder html, string command) =>
        html.Append("<p style=\"margin:0 0 16px;padding:10px 12px;background-color:").Append(Page).Append(";border-radius:6px;font-family:Consolas,Menlo,monospace;font-size:13px;line-height:20px;color:")
            .Append(Text).Append(";word-break:break-word\">").Append(Encode(command)).Append("</p>");

    /// <summary>A button to <paramref name="url"/>, and the address written out under it for when it cannot be clicked.</summary>
    public static void Button(StringBuilder html, string text, Uri url, string fallback)
    {
        ArgumentNullException.ThrowIfNull(url);
        var href = Encode(url.AbsoluteUri);
        html.Append("<table ").Append(Table).Append(" style=\"margin:28px 0 24px;border-collapse:separate\"><tr>")
            .Append("<td align=\"center\" bgcolor=\"").Append(Indigo).Append("\" style=\"border-radius:6px;background-color:").Append(Indigo).Append("\">")
            .Append("<a href=\"").Append(href).Append("\" target=\"_blank\" style=\"").Append(Font)
            .Append(";display:inline-block;padding:12px 28px;font-size:15px;line-height:20px;font-weight:600;color:#FFFFFF;text-decoration:none;border-radius:6px;border:1px solid ")
            .Append(Indigo).Append("\">").Append(Encode(text)).Append("</a></td></tr></table>")
            .Append("<p style=\"").Append(SmallStyle).Append("\">").Append(Encode(fallback)).Append("<br>")
            .Append("<a href=\"").Append(href).Append("\" style=\"").Append(LinkStyle).Append(";word-break:break-all\">").Append(href).Append("</a></p>");
    }

    /// <summary>
    /// The whole email: <paramref name="content"/> (HTML) in the card under <paramref name="heading"/>, and
    /// <paramref name="footer"/> (HTML: why the person gets the email) under the card. <paramref name="preview"/> is the
    /// line mail apps show after the subject in the inbox.
    /// </summary>
    public static string Document(IStringLocalizer l, string subject, string heading, string? preview, string content, string? footer)
    {
        ArgumentNullException.ThrowIfNull(l);
        var culture = CultureInfo.CurrentUICulture.Name;
        var lang = Encode(culture.Length == 0 ? "en" : culture);
        var html = new StringBuilder(6144);
        html.Append("<!DOCTYPE html><html lang=\"").Append(lang).Append("\" xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:o=\"urn:schemas-microsoft-com:office:office\"><head>")
            .Append("<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append("<meta name=\"x-apple-disable-message-reformatting\">")
            .Append("<meta name=\"color-scheme\" content=\"light\"><meta name=\"supported-color-schemes\" content=\"light\">")
            .Append("<title>").Append(Encode(subject)).Append("</title>")
            .Append("<!--[if mso]><noscript><xml><o:OfficeDocumentSettings><o:PixelsPerInch>96</o:PixelsPerInch></o:OfficeDocumentSettings></xml></noscript><![endif]-->")
            .Append("</head><body style=\"margin:0;padding:0;background-color:").Append(Page).Append(";word-spacing:normal\">");

        if (!string.IsNullOrEmpty(preview))
        {
            html.Append("<div style=\"display:none;font-size:1px;line-height:1px;max-height:0;max-width:0;opacity:0;overflow:hidden;mso-hide:all\" aria-hidden=\"true\">")
                .Append(Encode(preview)).Append(PreviewPadding).Append("</div>");
        }

        html.Append("<div role=\"article\" aria-label=\"").Append(Encode(subject)).Append("\" lang=\"").Append(lang).Append("\" style=\"background-color:").Append(Page).Append("\">")
            .Append("<table ").Append(Table).Append(" width=\"100%\" style=\"background-color:").Append(Page).Append("\"><tr><td align=\"center\" style=\"padding:32px 12px 40px\">")
            .Append("<!--[if mso]><table ").Append(Table).Append(" width=\"600\" align=\"center\"><tr><td><![endif]-->")
            .Append("<table ").Append(Table).Append(" width=\"100%\" style=\"max-width:600px;margin:0 auto\">")

            // The card: Nabu's indigo along its top, the logo, then the message.
            .Append("<tr><td style=\"background-color:#FFFFFF;border:1px solid ").Append(Rule).Append(";border-top:4px solid ").Append(Indigo).Append(";border-radius:8px\">")
            .Append("<table ").Append(Table).Append(" width=\"100%\">")
            .Append("<tr><td style=\"padding:24px 32px 20px;border-bottom:1px solid ").Append(Rule).Append("\">")
            .Append(Image(EmailImages.NabuLogo, "Nabu", centred: false)).Append("</td></tr>")
            .Append("<tr><td style=\"").Append(Font).Append(";padding:32px 32px 16px;color:").Append(Text).Append("\">")
            .Append("<h1 style=\"").Append(Font).Append(";font-size:22px;line-height:30px;font-weight:700;color:").Append(Text).Append(";margin:0 0 20px\">")
            .Append(Encode(heading)).Append("</h1>")
            .Append(content)
            .Append("</td></tr></table></td></tr>");

        if (!string.IsNullOrEmpty(footer))
        {
            html.Append("<tr><td align=\"center\" style=\"").Append(Font).Append(";padding:24px 24px 0;font-size:13px;line-height:20px;color:").Append(Muted).Append("\">")
                .Append(footer).Append("</td></tr>");
        }

        // Who makes Nabu.
        html.Append("<tr><td align=\"center\" style=\"padding:32px 24px 0\">")
            .Append(Image(EmailImages.DropbearSolutionsLogo, Maker, centred: true)).Append("</td></tr>")
            .Append("<tr><td align=\"center\" style=\"").Append(Font).Append(";padding:8px 24px 0;font-size:12px;line-height:18px;color:").Append(Muted).Append("\">")
            .Append(Encode(l["Nabu is made by {0}.", Maker])).Append("</td></tr>")
            .Append("</table>")
            .Append("<!--[if mso]></td></tr></table><![endif]-->")
            .Append("</td></tr></table></div></body></html>");
        return html.ToString();
    }

    /// <summary>
    /// The signature of the plain-text email, which by custom follows a line of two dashes and a space: the sender's
    /// (<paramref name="signature"/>), if it has one, and who makes Nabu.
    /// </summary>
    public static void TextFooter(IStringLocalizer l, StringBuilder text, string? signature = null)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(text);
        text.AppendLine().AppendLine("-- ");
        if (signature is not null)
        {
            text.AppendLine(signature);
        }

        text.AppendLine(l["Nabu is made by {0}.", Maker]);
    }

    /// <summary>A logo at its size; with images off, its name shows in its place in bold indigo.</summary>
    private static string Image(EmailImage image, string alt, bool centred) => string.Create(
        CultureInfo.InvariantCulture,
        $"<img src=\"{Encode(image.Source)}\" width=\"{image.Width}\" height=\"{image.Height}\" alt=\"{Encode(alt)}\" style=\"display:block;{(centred ? "margin:0 auto;" : string.Empty)}border:0;outline:none;text-decoration:none;width:{image.Width}px;height:{image.Height}px;{Font};font-size:18px;line-height:{image.Height}px;font-weight:700;color:{Indigo}\">");
}
