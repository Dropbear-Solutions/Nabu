using System.Collections.Concurrent;
using System.Net;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions.Authentication;
using Nabu.Infrastructure.Email;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>Stands in for graph.microsoft.com; records sendMail calls and answers with a fixed status.</summary>
public sealed class FakeGraph(HttpStatusCode status) : HttpMessageHandler, IGraphClientFactory
{
    public ConcurrentQueue<(Uri Uri, string Body)> Requests { get; } = new();

    public GraphServiceClient Create() =>
        new(new HttpClient(this, disposeHandler: false), new AnonymousAuthenticationProvider(), "https://graph.test/v1.0");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue((request.RequestUri!, await request.Content!.ReadAsStringAsync(cancellationToken)));
        return new HttpResponseMessage(status);
    }

    /// <summary>Configures <paramref name="factory"/> to send email through Graph via this fake.</summary>
    public void Use(NabuAppFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        factory.Settings["Email:Provider"] = "Graph";
        factory.Settings["Email:Graph:SenderUserIdOrUpn"] = "sender@nabu.test";
        factory.Settings["Email:Graph:TenantId"] = "00000000-0000-0000-0000-000000000001";
        factory.Settings["Authentication:Microsoft:TenantId"] = "common";
        factory.Settings["Authentication:Microsoft:ClientId"] = "00000000-0000-0000-0000-000000000002";
        factory.Settings["Authentication:Microsoft:ClientSecret"] = "client-secret-sentinel";
        factory.ServiceOverrides.Add(services => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IGraphClientFactory>(services, this));
    }
}
