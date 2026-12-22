using System.Globalization;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Email;

/// <summary>
/// Accessible HTML + text emails in Nabu's look, with its logo and its maker's (<see cref="EmailLayout"/>). Every dynamic
/// value is HTML-encoded. L10N-06: every sentence comes from the localiser in the current culture, so the caller renders
/// an email in its recipient's culture (<c>using (CultureScope.For(culture))</c>); a time is shown in the recipient's
/// time zone, and the zone is named.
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

    /// <summary>
    /// An email in the shared look (<see cref="EmailLayout"/>): <paramref name="heading"/>, the paragraphs, an optional
    /// button, and an optional closing <paramref name="footer"/> set apart at the foot of the message.
    /// </summary>
    public static EmailMessage Render(IStringLocalizer l, string to, string subject, string heading, IReadOnlyList<string> paragraphs, (string Text, Uri Url)? button, string? footer = null)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(paragraphs);
        var content = new StringBuilder();
        var text = new StringBuilder().AppendLine(heading).AppendLine();
        foreach (var paragraph in paragraphs)
        {
            EmailLayout.Paragraph(content, paragraph);
            text.AppendLine(paragraph).AppendLine();
        }

        if (button is { } link)
        {
            EmailLayout.Button(content, link.Text, link.Url, l["If the button does not work, copy this link into your browser:"]);
            text.Append(link.Text).Append(": ").AppendLine(link.Url.AbsoluteUri).AppendLine();
        }

        if (!string.IsNullOrEmpty(footer))
        {
            EmailLayout.Note(content, footer);
            text.AppendLine(footer);
        }

        EmailLayout.TextFooter(l, text);
        var html = EmailLayout.Document(l, subject, heading, paragraphs.Count > 0 ? paragraphs[0] : null, content.ToString(), footer: null);
        return new EmailMessage(to, subject, html, text.ToString());
    }

    /// <summary>
    /// L10N-06: <paramref name="utc"/> in the time zone <paramref name="timeZone"/> (an IANA id; UTC if it is missing or
    /// unknown), with the zone's name as the profile page lists it.
    /// </summary>
    internal static (DateTime Local, string Zone) InTimeZone(DateTime utc, string? timeZone)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return !string.IsNullOrEmpty(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone)
            ? (TimeZoneInfo.ConvertTimeFromUtc(utc, zone), timeZone.Replace('_', ' '))
            : (utc, "UTC");
    }
}
