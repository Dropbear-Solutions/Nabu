using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using Nabu.Core.Email;

namespace Nabu.Infrastructure.Email;

/// <summary>ADM-10: sends email through an SMTP server with MailKit.</summary>
internal sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var settings = options.Value;
        using var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(settings.FromName, settings.FromAddress));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = Body(message);

        using var client = new SmtpClient();
        await client.ConnectAsync(settings.Smtp.Host, settings.Smtp.Port, settings.Smtp.Security switch
        {
            SmtpSecurity.None => SecureSocketOptions.None,
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.Auto => SecureSocketOptions.Auto,
            _ => SecureSocketOptions.StartTls,
        }, cancellationToken);

        if (!string.IsNullOrEmpty(settings.Smtp.Username))
        {
            await client.AuthenticateAsync(settings.Smtp.Username, settings.Smtp.Password, cancellationToken);
        }

        await client.SendAsync(new SendRequest(mime), cancellationToken);
        await client.DisconnectAsync(quit: true, cancellationToken);
    }

    /// <summary>
    /// The text and the HTML as alternatives, with the logos the HTML shows (<see cref="EmailImages"/>) in a
    /// multipart/related part beside it: each inline, and found by its Content-ID.
    /// </summary>
    internal static MimeEntity Body(EmailMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var body = new BodyBuilder { HtmlBody = message.HtmlBody, TextBody = message.TextBody };
        foreach (var image in EmailImages.In(message.HtmlBody))
        {
            var part = body.LinkedResources.Add(image.FileName, image.Content, new ContentType(EmailImage.MediaType, EmailImage.MediaSubtype));
            part.ContentId = image.ContentId;
        }

        return body.ToMessageBody();
    }
}
