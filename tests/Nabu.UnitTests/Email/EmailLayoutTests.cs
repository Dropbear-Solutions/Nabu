using System.Buffers.Binary;
using Microsoft.Extensions.Localization;
using MimeKit;
using Nabu.Core.Email;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Email;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Notifications;

namespace Nabu.UnitTests.Email;

/// <summary>
/// Every email has the same look (<see cref="EmailLayout"/>): the Nabu logo at its head, and at its foot the Dropbear
/// Solutions logo and who makes Nabu. The logos go with the email as inline parts, through SMTP and Microsoft Graph alike.
/// </summary>
public sealed class EmailLayoutTests
{
    private const string NabuLogo = "cid:nabu-logo@nabu";
    private const string DropbearLogo = "cid:dropbear-solutions-logo@nabu";
    private const string Credit = "Nabu is made by Dropbear Solutions.";

    private static readonly IStringLocalizer English = new NeutralStringLocalizer();
    private static readonly Uri Link = new("https://nabu.test/x?a=1&b=2");

    [Fact]
    public void Every_email_shows_the_Nabu_logo_at_its_head_and_who_makes_Nabu_at_its_foot()
    {
        foreach (var message in Emails())
        {
            var html = message.HtmlBody;
            html.Should().StartWith("<!DOCTYPE html>").And.EndWith("</html>");
            html.Should().Contain($"src=\"{NabuLogo}\"").And.Contain("alt=\"Nabu\"")
                .And.Contain($"src=\"{DropbearLogo}\"").And.Contain("alt=\"Dropbear Solutions\"")
                .And.Contain(Credit);
            html.IndexOf(NabuLogo, StringComparison.Ordinal).Should().BeLessThan(html.IndexOf("<h1", StringComparison.Ordinal), message.Subject);
            html.IndexOf(DropbearLogo, StringComparison.Ordinal).Should().BeGreaterThan(html.IndexOf("</h1>", StringComparison.Ordinal), message.Subject);
            EmailImages.In(html).Should().Equal(EmailImages.All);
            message.TextBody.Should().EndWith("-- " + Environment.NewLine + Credit + Environment.NewLine, message.Subject);
        }
    }

    [Fact]
    public void The_inbox_preview_is_the_first_sentence_of_the_message()
    {
        var message = EmailTemplates.PasswordReset(English, "a@example.com", Link);

        var body = message.HtmlBody[message.HtmlBody.IndexOf("<body", StringComparison.Ordinal)..];
        body.Should().MatchRegex("^<body[^>]*><div style=\"display:none;[^\"]*\" aria-hidden=\"true\">Someone asked to reset the password");
    }

    [Fact]
    public void The_logos_are_PNGs_twice_the_size_they_are_shown_at()
    {
        EmailImages.All.Select(image => image.ContentId).Should().OnlyHaveUniqueItems();
        foreach (var image in EmailImages.All)
        {
            image.Content.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
            BinaryPrimitives.ReadInt32BigEndian(image.Content.AsSpan(16)).Should().Be(image.Width * 2, image.FileName);
            BinaryPrimitives.ReadInt32BigEndian(image.Content.AsSpan(20)).Should().Be(image.Height * 2, image.FileName);
        }
    }

    [Fact]
    public void Smtp_sends_the_logos_inline_beside_the_html()
    {
        var body = SmtpEmailSender.Body(EmailTemplates.PasswordReset(English, "a@example.com", Link));

        var alternative = body.Should().BeOfType<MultipartAlternative>().Subject;
        alternative.OfType<TextPart>().Should().ContainSingle(part => part.IsPlain);
        var related = alternative.OfType<MultipartRelated>().Should().ContainSingle().Subject;
        related.Root.Should().BeOfType<TextPart>().Which.IsHtml.Should().BeTrue();
        var images = related.OfType<MimePart>().Where(part => part.ContentType.MimeType == "image/png").ToList();
        images.Select(part => part.ContentId).Should().Equal("nabu-logo@nabu", "dropbear-solutions-logo@nabu");
        images.Should().OnlyContain(part => part.ContentDisposition != null && part.ContentDisposition.Disposition == ContentDisposition.Inline);
        using var content = new MemoryStream();
        images[0].Content!.DecodeTo(content, TestContext.Current.CancellationToken);
        content.ToArray().Should().Equal(EmailImages.NabuLogo.Content);
    }

    [Fact]
    public void Smtp_sends_html_that_shows_no_logo_without_them()
    {
        var body = SmtpEmailSender.Body(new EmailMessage("a@example.com", "Subject", "<p>Hi</p>", "Hi"));

        body.Should().BeOfType<MultipartAlternative>().Which.OfType<MultipartRelated>().Should().BeEmpty();
    }

    private static IEnumerable<EmailMessage> Emails()
    {
        var expires = new DateTime(2026, 12, 13, 9, 30, 0, DateTimeKind.Utc);
        yield return EmailTemplates.TestEmail(English, "a@example.com", "Smtp");
        yield return EmailTemplates.Invitation(English, "a@example.com", "Eve", "Acme", WorkspaceRole.Editor, Link, expires, "Europe/London");
        yield return EmailTemplates.ConfirmEmail(English, "a@example.com", "Eve", Link);
        yield return EmailTemplates.PasswordReset(English, "a@example.com", Link);
        yield return EmailTemplates.AccountAlreadyExists(English, "a@example.com", Link, Link);
        yield return EmailTemplates.EntraCredentialExpiring(English, "a@example.com", certificate: false, expires, expired: false, daysLeft: 3, "UTC", Link);

        var view = new NotificationView(
            Guid.NewGuid(), NotificationTypes.Mention, "Eve mentioned you", Guid.NewGuid(), "Eve", ItemType.Guide, Guid.NewGuid(), "Item", Guid.NewGuid(), "Look", "/guides/1", expires, null);
        yield return NotificationEmails.Single(English, "a@example.com", view, Link, Link);
        yield return NotificationEmails.Digest(English, "a@example.com", [view], "UTC", path => new Uri(Link, path), Link, Link);
    }
}
