using Nabu.Core.Email;
using Nabu.Core.Jobs;

namespace Nabu.Infrastructure.Email;

/// <summary>Background email delivery. Sensitive: links in the body (invitations, password resets) are encrypted in the queue.</summary>
public sealed record SendEmailJob(string To, string Subject, string HtmlBody, string TextBody) : IJobPayload
{
    public static string JobType => "email.send";

    public static bool IsSensitive => true;

    public static int MaxAttempts => 8;
}

internal sealed class SendEmailJobHandler(IEmailSender sender) : IJobHandler<SendEmailJob>
{
    public Task HandleAsync(SendEmailJob payload, JobContext context, CancellationToken cancellationToken) =>
        sender.SendAsync(new EmailMessage(payload.To, payload.Subject, payload.HtmlBody, payload.TextBody), cancellationToken);
}

/// <summary>Queues email through the job queue. The caller saves its unit of work to commit the job.</summary>
internal sealed class EmailQueue(IJobQueue jobs) : IEmailQueue
{
    public Guid Queue(EmailMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return jobs.Enqueue(new SendEmailJob(message.To, message.Subject, message.HtmlBody, message.TextBody)).Id;
    }
}
