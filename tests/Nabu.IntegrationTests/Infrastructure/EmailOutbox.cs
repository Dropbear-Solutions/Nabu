using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Nabu.Core.Email;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>Collects emails "sent" by the job queue when a test captures email instead of using a real provider.</summary>
public sealed partial class EmailOutbox
{
    private readonly ConcurrentQueue<EmailMessage> _messages = new();

    public IReadOnlyCollection<EmailMessage> Messages => _messages;

    public void Add(EmailMessage message) => _messages.Enqueue(message);

    public EmailMessage To(string address) =>
        _messages.Where(m => string.Equals(m.To, address, StringComparison.OrdinalIgnoreCase)).Should().ContainSingle($"one email to {address}").Subject;

    public IReadOnlyList<EmailMessage> AllTo(string address) =>
        [.. _messages.Where(m => string.Equals(m.To, address, StringComparison.OrdinalIgnoreCase))];

    /// <summary>The first link in the plain-text body whose path starts with <paramref name="path"/>, as an app-relative URL.</summary>
    public static string LinkIn(EmailMessage message, string path)
    {
        var match = Link().Matches(message.TextBody).Select(m => new Uri(m.Value)).FirstOrDefault(u => u.AbsolutePath.StartsWith(path, StringComparison.OrdinalIgnoreCase));
        match.Should().NotBeNull($"the email should link to {path}");
        return match!.PathAndQuery;
    }

    [GeneratedRegex(@"https://nabu\.test/[^\s""<]+")]
    private static partial Regex Link();
}

internal sealed class OutboxEmailSender(EmailOutbox outbox) : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        outbox.Add(message);
        return Task.CompletedTask;
    }
}
