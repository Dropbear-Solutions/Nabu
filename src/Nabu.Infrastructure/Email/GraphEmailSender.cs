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
    {
        var ms = microsoft.Value;
        var tenant = EmailOptionsValidator.GraphTenant(email.Value, ms);
        var authority = new Uri(ms.Instance);
        Azure.Core.TokenCredential credential = credentials.Certificate is { } certificate
            ? new ClientCertificateCredential(tenant, ms.ClientId, certificate, new ClientCertificateCredentialOptions { AuthorityHost = authority })
            : new ClientSecretCredential(tenant, ms.ClientId, ms.ClientSecret, new ClientSecretCredentialOptions { AuthorityHost = authority });
        var baseUrl = new Uri(email.Value.Graph.BaseUrl);
        var scope = $"{baseUrl.GetLeftPart(UriPartial.Authority)}/.default";
        return new GraphServiceClient(credential, [scope], email.Value.Graph.BaseUrl);
    });

    public GraphServiceClient Create() => _client.Value;

    public void Dispose()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }
}

/// <summary>ADM-10: sends email with Microsoft Graph <c>POST /users/{sender}/sendMail</c> (application permission Mail.Send).</summary>
internal sealed class GraphEmailSender(IGraphClientFactory clientFactory, IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var settings = options.Value;
        var body = new SendMailPostRequestBody
        {
            Message = new Message
            {
                Subject = message.Subject,
                Body = new ItemBody { ContentType = BodyType.Html, Content = message.HtmlBody },
                ToRecipients = [new Recipient { EmailAddress = new EmailAddress { Address = message.To } }],
            },
            SaveToSentItems = settings.Graph.SaveToSentItems,
        };

        await clientFactory.Create().Users[settings.Graph.SenderUserIdOrUpn].SendMail.PostAsync(body, cancellationToken: cancellationToken);
    }
}
