namespace Nabu.Core.Email;

/// <summary>An email ready to send. Bodies are never logged.</summary>
public sealed record EmailMessage(string To, string Subject, string HtmlBody, string TextBody);

/// <summary>
/// Sends email through the configured provider (Microsoft Graph or SMTP, ADM-10). Only the email job calls this;
/// web requests queue email instead of sending it.
/// </summary>
public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>Queues an email for background delivery with retries.</summary>
public interface IEmailQueue
{
    /// <summary>Stages the email job in the caller's unit of work and returns its job id; the caller saves.</summary>
    Guid Queue(EmailMessage message);
}
