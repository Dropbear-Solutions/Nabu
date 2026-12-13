using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Users.Item.SendMail;
using Nabu.Core.Email;
using Nabu.Infrastructure.Configuration;

namespace Nabu.Infrastructure.Email;

/// <summary>Creates the Graph client. Replaced in tests to point at a fake Graph endpoint.</summary>
public interface IGraphClientFactory
{
    GraphServiceClient Create();
}

/// <summary>
/// Client-credentials Graph client using the same app registration as Microsoft sign-in, with its client secret or,
/// SEC-19, its certificate. The token is cached by Azure.Identity, so one client is reused for the life of the process.
/// </summary>
internal sealed class GraphClientFactory(IOptions<EmailOptions> email, IOptions<MicrosoftAuthenticationOptions> microsoft, EntraCredentials credentials)
    : IGraphClientFactory, IDisposable
{
    private readonly Lazy<GraphServiceClient> _client = new(() =>
        new GraphServiceClient(Credential(email.Value, microsoft.Value, credentials.Certificate), [Scope(email.Value)], email.Value.Graph.BaseUrl));

    public GraphServiceClient Create() => _client.Value;

    public void Dispose()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }

    /// <summary>What Graph email asks Entra ID for: the application permissions granted on Graph's host.</summary>
    internal static string Scope(EmailOptions email) => $"{new Uri(email.Graph.BaseUrl).GetLeftPart(UriPartial.Authority)}/.default";

    /// <summary>
    /// The credential Graph email gets its tokens with: SEC-19, a client assertion signed by the app registration's
    /// certificate when one is configured, or else its client secret. Tests pass <paramref name="transport"/> to answer
    /// for Entra ID; Nabu never does.
    /// </summary>
    internal static TokenCredential Credential(
        EmailOptions email,
        MicrosoftAuthenticationOptions microsoft,
        X509Certificate2? certificate,
        HttpPipelineTransport? transport = null)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(microsoft);
        var tenant = EmailOptionsValidator.GraphTenant(email, microsoft);
        var authority = new Uri(microsoft.Instance);
        if (certificate is not null)
        {
            return new ClientCertificateCredential(tenant, microsoft.ClientId, certificate, With(new ClientCertificateCredentialOptions { AuthorityHost = authority }, transport));
        }

        return new ClientSecretCredential(tenant, microsoft.ClientId, microsoft.ClientSecret, With(new ClientSecretCredentialOptions { AuthorityHost = authority }, transport));
    }

    private static T With<T>(T options, HttpPipelineTransport? transport)
        where T : ClientOptions
    {
        if (transport is not null)
        {
            options.Transport = transport;
        }

        return options;
    }
}

/// <summary>ADM-10: sends email with Microsoft Graph <c>POST /users/{sender}/sendMail</c> (application permission Mail.Send).</summary>
internal sealed class GraphEmailSender(IGraphClientFactory clientFactory, IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var settings = options.Value;
        var mail = new Message
        {
            Subject = message.Subject,
            Body = new ItemBody { ContentType = BodyType.Html, Content = message.HtmlBody },
            ToRecipients = [new Recipient { EmailAddress = new EmailAddress { Address = message.To } }],
        };

        // The logos the HTML shows (EmailImages), as inline attachments it finds by their Content-ID. Set only when
        // there are some: the SDK sends a property it was given even when it is null.
        var images = EmailImages.In(message.HtmlBody);
        if (images.Count > 0)
        {
            mail.Attachments = [.. images.Select(image => new FileAttachment
            {
                Name = image.FileName,
                ContentType = EmailImage.ContentType,
                ContentBytes = image.Content,
                ContentId = image.ContentId,
                IsInline = true,
            })];
        }

        var body = new SendMailPostRequestBody { Message = mail, SaveToSentItems = settings.Graph.SaveToSentItems };

        await clientFactory.Create().Users[settings.Graph.SenderUserIdOrUpn].SendMail.PostAsync(body, cancellationToken: cancellationToken);
    }
}
