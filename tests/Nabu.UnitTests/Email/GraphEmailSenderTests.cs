using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Core.Pipeline;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Kiota.Abstractions.Authentication;
using Nabu.Core.Email;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Email;

namespace Nabu.UnitTests.Email;

/// <summary>
/// ADM-10: Graph email is sent as POST /users/{sender}/sendMail. SEC-19: with a certificate, its token is asked for
/// with a client assertion the certificate signs, never with a secret.
/// </summary>
public sealed class GraphEmailSenderTests
{
    private const string ClientId = "11111111-2222-3333-4444-555555555555";
    private const string Tenant = "00000000-0000-0000-0000-0000000000aa";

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
        message.EnumerateObject().Should().NotContain(p => string.Equals(p.Name, "attachments", StringComparison.OrdinalIgnoreCase), "the HTML shows no logo");
    }

    [Fact]
    public async Task Sends_the_logos_an_email_shows_as_inline_attachments()
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        using var graph = new GraphServiceClient(http, new AnonymousAuthenticationProvider(), "https://graph.test/v1.0");
        var options = Options.Create(new EmailOptions { Provider = EmailProvider.Graph, Graph = { SenderUserIdOrUpn = "sender@example.com" } });

        await new GraphEmailSender(new StubFactory(graph), options).SendAsync(
            EmailTemplates.TestEmail(new Nabu.Infrastructure.Localization.NeutralStringLocalizer(), "to@example.com", "Graph"), TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        var attachments = Get(Get(body.RootElement, "message"), "attachments").EnumerateArray().ToList();
        attachments.Select(a => Get(a, "contentId").GetString()).Should().Equal("nabu-logo@nabu", "dropbear-solutions-logo@nabu");
        attachments.Should().OnlyContain(a =>
            Get(a, "@odata.type").GetString() == "#microsoft.graph.fileAttachment"
            && Get(a, "isInline").GetBoolean()
            && Get(a, "contentType").GetString() == "image/png");
        Convert.FromBase64String(Get(attachments[0], "contentBytes").GetString()!).Should().Equal(EmailImages.NabuLogo.Content);
    }

    [Fact]
    public async Task With_a_certificate_the_token_is_asked_for_with_a_client_assertion_the_certificate_signed_SEC_19()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Nabu Graph test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        using var entra = new FakeEntra();
        var email = new EmailOptions { Provider = EmailProvider.Graph, Graph = { TenantId = Tenant, SenderUserIdOrUpn = "sender@example.com" } };
        var microsoft = new MicrosoftAuthenticationOptions { TenantId = "organizations", ClientId = ClientId, ClientSecret = "secret-that-must-not-be-sent" };

        // The fake is Entra ID: every request the credential makes reaches it, and nothing reaches Microsoft.
        var credential = Nabu.Infrastructure.Email.GraphClientFactory.Credential(email, microsoft, certificate, new HttpClientTransport(entra));
        var token = await credential.GetTokenAsync(new TokenRequestContext([Nabu.Infrastructure.Email.GraphClientFactory.Scope(email)]), TestContext.Current.CancellationToken);

        token.Token.Should().Be(FakeEntra.AccessToken);
        entra.Unexpected.Should().BeEmpty();
        var (endpoint, form) = entra.TokenRequests.Should().ContainSingle().Subject;
        endpoint.Should().Be($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token", "Graph email asks its own tenant");
        form["grant_type"].Should().Be("client_credentials");
        form["client_id"].Should().Be(ClientId);
        form["scope"].Should().Be("https://graph.microsoft.com/.default");
        form.Should().NotContainKey("client_secret");
        form["client_assertion_type"].Should().Be("urn:ietf:params:oauth:client-assertion-type:jwt-bearer");

        // The assertion is from the app registration, for this token endpoint, and names the certificate that signed it.
        var assertion = new JsonWebToken(form["client_assertion"]);
        (assertion.Issuer, assertion.Subject, assertion.Audiences.Single()).Should().Be((ClientId, ClientId, endpoint));
        var named = assertion.TryGetHeaderValue<string>("x5t#S256", out var sha256)
            ? (Header: "x5t#S256", Value: sha256, Expected: Base64UrlEncoder.Encode(certificate.GetCertHash(HashAlgorithmName.SHA256)))
            : (Header: "x5t", Value: assertion.X5t, Expected: Base64UrlEncoder.Encode(certificate.GetCertHash()));
        named.Value.Should().Be(named.Expected, $"Entra ID finds the certificate by its thumbprint ({named.Header})");
        using var publicPart = X509CertificateLoader.LoadCertificate(certificate.RawData);
        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(form["client_assertion"], new TokenValidationParameters
        {
            ValidIssuer = ClientId,
            ValidAudience = endpoint,
            IssuerSigningKey = new X509SecurityKey(publicPart),
        });
        validation.IsValid.Should().BeTrue(validation.Exception?.Message);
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

    /// <summary>
    /// SEC-19: stands in for Entra ID. It keeps the form of every token request and answers it with a token, answers
    /// instance discovery should the identity library ask, and keeps anything else it is asked.
    /// </summary>
    private sealed class FakeEntra : HttpMessageHandler
    {
        public const string AccessToken = "token-from-the-fake-entra-id";

        public ConcurrentQueue<(string Endpoint, Dictionary<string, string> Form)> TokenRequests { get; } = new();

        public ConcurrentQueue<string> Unexpected { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Post && uri.AbsolutePath.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                TokenRequests.Enqueue((uri.GetLeftPart(UriPartial.Path), form.ToDictionary(f => f.Key, f => f.Value.ToString(), StringComparer.Ordinal)));
                return Json($$"""{"token_type":"Bearer","expires_in":3600,"ext_expires_in":3600,"access_token":"{{AccessToken}}"}""");
            }

            if (uri.AbsolutePath.EndsWith("/discovery/instance", StringComparison.Ordinal))
            {
                return Json("""
                    {"tenant_discovery_endpoint":"https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration","api-version":"1.1",
                     "metadata":[{"preferred_network":"login.microsoftonline.com","preferred_cache":"login.windows.net","aliases":["login.microsoftonline.com","login.windows.net"]}]}
                    """);
            }

            Unexpected.Enqueue($"{request.Method} {uri}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
