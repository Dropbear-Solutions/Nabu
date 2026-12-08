using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Email;

/// <summary>
/// Plain, accessible HTML + text emails. Every dynamic value is HTML-encoded. L10N-06: every sentence comes from the
/// localiser in the current culture, so the caller renders an email in its recipient's culture
/// (<c>using (CultureScope.For(culture))</c>); a time is shown in the recipient's time zone, and the zone is named.
/// </summary>
public static class EmailTemplates
{
    public static EmailMessage TestEmail(IStringLocalizer l, string to, string provider)
    {
        ArgumentNullException.ThrowIfNull(l);
        return Render(
            l,
            to,
            l["Nabu test email"],
            l["Email is working"],
            [l["This test email was sent by Nabu through the {0} provider. No action is needed.", provider]],
            button: null);
    }

    /// <summary>
    /// USR-04: invitation with a 7-day link. The recipient has no account yet, so the expiry is shown in the inviter's
    /// time zone (<paramref name="timeZone"/>, an IANA id; UTC if it is unknown) and the zone is named.
    /// </summary>
    public static EmailMessage Invitation(
        IStringLocalizer l,
        string to,
        string inviterName,
        string workspaceName,
        WorkspaceRole role,
        Uri acceptUrl,
        DateTime expiresUtc,
        string? timeZone)
    {
        ArgumentNullException.ThrowIfNull(l);
        var (expires, zone) = InTimeZone(expiresUtc, timeZone);
        return Render(
            l,
            to,
            l["{0} invited you to {1} on Nabu", inviterName, workspaceName],
            l["Join {0} on Nabu", workspaceName],
            [
                role switch
                {
                    WorkspaceRole.Owner => l["{0} invited you to join the {1} workspace as an Owner.", inviterName, workspaceName],
                    WorkspaceRole.Admin => l["{0} invited you to join the {1} workspace as an Admin.", inviterName, workspaceName],
                    WorkspaceRole.Editor => l["{0} invited you to join the {1} workspace as an Editor.", inviterName, workspaceName],
                    WorkspaceRole.Viewer => l["{0} invited you to join the {1} workspace as a Viewer.", inviterName, workspaceName],
                    _ => l["{0} invited you to join the {1} workspace as a Guest.", inviterName, workspaceName],
                },
                l["Nabu turns processes recorded in the browser into step-by-step guides."],
            ],
            (l["Accept invitation"], acceptUrl),
            l[
                "This invitation expires on {0} at {1} ({2}). If you weren't expecting it, you can ignore this email.",
                expires.ToString("D", CultureInfo.CurrentCulture),
                expires.ToString("t", CultureInfo.CurrentCulture),
                zone]);
    }

    /// <summary>SEC-02: email verification for self-registered accounts.</summary>
    public static EmailMessage ConfirmEmail(IStringLocalizer l, string to, string displayName, Uri confirmUrl)
    {
        ArgumentNullException.ThrowIfNull(l);
        return Render(
            l,
            to,
            l["Confirm your email address for Nabu"],
            l["Confirm your email address"],
            [l["Hi {0}, confirm your email address to finish creating your Nabu account.", displayName]],
            (l["Confirm email address"], confirmUrl),
            l["If you didn't create a Nabu account, you can ignore this email."]);
    }

    /// <summary>SEC-02: password reset.</summary>
    public static EmailMessage PasswordReset(IStringLocalizer l, string to, Uri resetUrl)
    {
        ArgumentNullException.ThrowIfNull(l);
        return Render(
            l,
            to,
            l["Reset your Nabu password"],
            l["Reset your password"],
            [l["Someone asked to reset the password for your Nabu account. Use the button below to choose a new password. The link works for 3 hours."]],
            (l["Choose a new password"], resetUrl),
            l["If you didn't ask for this, you can ignore this email; your password has not changed."]);
    }

    /// <summary>Sent instead of a second account when someone registers with an address that already has one (no account enumeration).</summary>
    public static EmailMessage AccountAlreadyExists(IStringLocalizer l, string to, Uri signInUrl, Uri resetUrl)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(resetUrl);
        return Render(
            l,
            to,
            l["You already have a Nabu account"],
            l["You already have an account"],
            [
                l["Someone tried to register a new Nabu account with this email address, but you already have one."],
                l["Sign in instead, or reset your password if you have forgotten it: {0}", resetUrl.AbsoluteUri],
            ],
            (l["Sign in"], signInUrl),
            l["If this wasn't you, you can ignore this email."]);
    }

    /// <summary>
    /// ADM-11 (ADR 0039): to workspace owners and admins, every day from 7 days before the app registration's client
    /// secret or certificate expires, and after it has. The day is shown in the recipient's time zone, named.
    /// </summary>
    public static EmailMessage EntraCredentialExpiring(
        IStringLocalizer l,
        string to,
        bool certificate,
        DateTime expiresUtc,
        bool expired,
        int daysLeft,
        string? timeZone,
        Uri settingsUrl)
    {
        ArgumentNullException.ThrowIfNull(l);
        var (expires, zone) = InTimeZone(expiresUtc, timeZone);
        var day = expires.ToString("D", CultureInfo.CurrentCulture);
        string subject;
        string first;
        if (expired)
        {
            subject = l["Microsoft sign-in for Nabu has stopped working"];
            first = certificate
                ? l["The certificate that Nabu uses for Microsoft sign-in and email expired on {0} ({1}). Until it is renewed, people cannot sign in with Microsoft and Nabu cannot send email through Microsoft 365.", day, zone]
                : l["The client secret that Nabu uses for Microsoft sign-in and email expired on {0} ({1}). Until it is renewed, people cannot sign in with Microsoft and Nabu cannot send email through Microsoft 365.", day, zone];
        }
        else
        {
            subject = daysLeft == 1
                ? l["Microsoft sign-in for Nabu stops working tomorrow"]
                : l["Microsoft sign-in for Nabu stops working in {0} days", daysLeft];
            first = certificate
                ? l["The certificate that Nabu uses for Microsoft sign-in and email expires on {0} ({1}). After that, people cannot sign in with Microsoft and Nabu cannot send email through Microsoft 365.", day, zone]
                : l["The client secret that Nabu uses for Microsoft sign-in and email expires on {0} ({1}). After that, people cannot sign in with Microsoft and Nabu cannot send email through Microsoft 365.", day, zone];
        }

        return Render(
            l,
            to,
            subject,
            expired ? l["Renew the Microsoft credential now"] : l["Renew the Microsoft credential"],
            [
                first,
                certificate
                    ? l["Whoever runs the Nabu server should add a new certificate to the app registration in the Microsoft Entra admin centre and give it to Nabu (docs/microsoft-setup.md, “Renewing the credential”)."]
                    : l["Whoever runs the Nabu server should add a new client secret to the app registration in the Microsoft Entra admin centre and give it to Nabu (docs/microsoft-setup.md, “Renewing the credential”)."],
            ],
            (l["Open workspace settings"], settingsUrl),
            l["You get this email every day, because you are an owner or admin of a workspace on this Nabu server, until the credential is renewed."]);
    }

    public static EmailMessage Render(IStringLocalizer l, string to, string subject, string heading, IReadOnlyList<string> paragraphs, (string Text, Uri Url)? button, string? footer = null)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(paragraphs);
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>")
            .Append(WebUtility.HtmlEncode(subject))
            .Append("</title></head><body style=\"margin:0;padding:24px;background:#f6f7f9;font-family:Segoe UI,Helvetica,Arial,sans-serif;color:#1f2328\">")
            .Append("<div style=\"max-width:560px;margin:0 auto;background:#ffffff;border-radius:8px;padding:32px\">")
            .Append("<h1 style=\"font-size:20px;margin:0 0 16px\">").Append(WebUtility.HtmlEncode(heading)).Append("</h1>");
        foreach (var paragraph in paragraphs)
        {
            html.Append("<p style=\"font-size:15px;line-height:1.5;margin:0 0 16px\">").Append(WebUtility.HtmlEncode(paragraph)).Append("</p>");
        }

        var text = new StringBuilder().AppendLine(heading).AppendLine();
        foreach (var paragraph in paragraphs)
        {
            text.AppendLine(paragraph).AppendLine();
        }

        if (button is { } link)
        {
            var url = WebUtility.HtmlEncode(link.Url.AbsoluteUri);
            html.Append("<p style=\"margin:24px 0\"><a href=\"").Append(url)
                .Append("\" style=\"background:#0d6efd;color:#ffffff;text-decoration:none;padding:10px 18px;border-radius:6px;display:inline-block\">")
                .Append(WebUtility.HtmlEncode(link.Text)).Append("</a></p>")
                .Append("<p style=\"font-size:13px;color:#59636e;word-break:break-all\">")
                .Append(WebUtility.HtmlEncode(l["If the button does not work, copy this link into your browser:"])).Append("<br>")
                .Append(url).Append("</p>");
            text.Append(link.Text).Append(": ").AppendLine(link.Url.AbsoluteUri).AppendLine();
        }

        if (!string.IsNullOrEmpty(footer))
        {
            html.Append("<p style=\"font-size:13px;color:#59636e;margin-top:24px\">").Append(WebUtility.HtmlEncode(footer)).Append("</p>");
            text.AppendLine(footer);
        }

        html.Append("</div></body></html>");
        return new EmailMessage(to, subject, html.ToString(), text.ToString());
    }

    /// <summary>
    /// L10N-06: <paramref name="utc"/> in the time zone <paramref name="timeZone"/> (an IANA id; UTC if it is missing or
    /// unknown), with the zone's name as the profile page lists it.
    /// </summary>
    private static (DateTime Local, string Zone) InTimeZone(DateTime utc, string? timeZone)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return !string.IsNullOrEmpty(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone)
            ? (TimeZoneInfo.ConvertTimeFromUtc(utc, zone), timeZone.Replace('_', ' '))
            : (utc, "UTC");
    }
}
