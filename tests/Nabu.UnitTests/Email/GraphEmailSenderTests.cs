using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions.Authentication;
using Nabu.Core.Email;
using Nabu.Infrastructure.Email;

namespace Nabu.UnitTests.Email;

/// <summary>ADM-10: Graph email is sent as POST /users/{sender}/sendMail.</summary>
public sealed class GraphEmailSenderTests
{
    [Fact]
    public async Task Posts_sendMail_for_the_configured_sender()
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        using var graph = new GraphServiceClient(http, new AnonymousAuthenticationProvider(), "https://graph.test/v1.0");
        var factory = new StubFactory(graph);
        var options = Options.Create(new EmailOptions
        {
            Provider = EmailProvider.Graph,
            FromAddress = "nabu@example.com",
            Graph = { SenderUserIdOrUpn = "sender@example.com", SaveToSentItems = true },
        });

        await new GraphEmailSender(factory, options).SendAsync(
            new EmailMessage("to@example.com", "Hello", "<p>Hi</p>", "Hi"), TestContext.Current.CancellationToken);

        handler.Request!.Method.Should().Be(HttpMethod.Post);
        Uri.UnescapeDataString(handler.Request.RequestUri!.AbsoluteUri).Should().Be("https://graph.test/v1.0/users/sender@example.com/sendMail");
        using var body = JsonDocument.Parse(handler.Body!);
        var message = Get(body.RootElement, "message");
        Get(message, "subject").GetString().Should().Be("Hello");
        Get(Get(message, "body"), "contentType").GetString().Should().Be("html");
        Get(Get(Get(message, "toRecipients")[0], "emailAddress"), "address").GetString().Should().Be("to@example.com");
        Get(body.RootElement, "saveToSentItems").GetBoolean().Should().BeTrue();
    }

    // Graph treats JSON property names case-insensitively; the SDK writes action parameters in PascalCase.
    private static JsonElement Get(JsonElement element, string name) =>
        element.EnumerateObject().Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    private sealed class StubFactory(GraphServiceClient client) : IGraphClientFactory
    {
        public GraphServiceClient Create() => client;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
