using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using Anthropic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nabu.Core.Ai;
using OpenAI;

namespace Nabu.Infrastructure.Ai;

/// <summary>
/// AI-01 (ADR 0062): makes the <see cref="IChatClient"/> for a provider. Only <see cref="AiGateway"/> uses it, so every
/// call goes through the gateway's redaction and limits (AI-08, AI-07). Tests replace it with a recording fake.
/// </summary>
public interface IAiClientFactory
{
    /// <summary>A chat client for <paramref name="connection"/> that talks to <paramref name="model"/>.</summary>
    IChatClient Create(AiConnection connection, string model);
}

/// <summary>
/// The real factory. OpenAI-compatible services and Azure OpenAI go through OpenAI's client library (Azure through its
/// v1 API); Anthropic through Anthropic's own, which also speaks <see cref="IChatClient"/>. A workspace's own endpoint is
/// reached through <see cref="WorkspaceClient"/>, whose connections only go to public addresses unless the operator
/// allows the host (<see cref="AiOptions.AllowedPrivateHosts"/>).
/// </summary>
internal sealed class AiClientFactory(IHttpClientFactory http, IOptionsMonitor<AiOptions> options) : IAiClientFactory
{
    /// <summary>The HTTP client for the server's provider: the operator's choice, with the server's proxy settings.</summary>
    public const string ServerClient = "Nabu.Ai";

    /// <summary>The HTTP client for a workspace's own provider: no proxy, no redirects, public addresses only.</summary>
    public const string WorkspaceClient = "Nabu.Ai.Workspace";

    public IChatClient Create(AiConnection connection, string model)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var timeout = TimeSpan.FromSeconds(options.CurrentValue.TimeoutSeconds);
        var client = http.CreateClient(connection.WorkspaceOwned ? WorkspaceClient : ServerClient);
        client.Timeout = timeout;
        return connection.Provider switch
        {
            AiProvider.OpenAiCompatible => OpenAi(client, OpenAiEndpoint(connection.Endpoint), connection.ApiKey, model, timeout),
            AiProvider.AzureOpenAi => OpenAi(client, AzureEndpoint(connection.Endpoint!), connection.ApiKey, model, timeout),
            AiProvider.Anthropic => Anthropic(client, connection, model, timeout),
            _ => throw new InvalidOperationException("AI has no provider."),
        };
    }

    /// <summary>The base address of an OpenAI-compatible service: OpenAI's own when none is set.</summary>
    public static Uri OpenAiEndpoint(string? endpoint) =>
        string.IsNullOrWhiteSpace(endpoint) ? new Uri("https://api.openai.com/v1/") : WithSlash(new Uri(endpoint.Trim()));

    /// <summary>Azure OpenAI's v1 API under the resource's address: <c>https://{resource}.openai.azure.com/openai/v1/</c>.</summary>
    public static Uri AzureEndpoint(string endpoint)
    {
        var uri = new Uri(endpoint.Trim());
        return uri.AbsolutePath.Contains("/openai/v1", StringComparison.OrdinalIgnoreCase)
            ? WithSlash(uri)
            : new Uri(uri.GetLeftPart(UriPartial.Authority) + "/openai/v1/");
    }

    /// <summary>Whether a workspace's endpoint may be reached at <paramref name="address"/> (SSRF defence, ADR 0062).</summary>
    public static bool Allows(AiOptions options, string host, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Webhooks.WebhookAddresses.IsPublic(address)
            || options.AllowedPrivateHosts.Any(h => h.Trim() == "*" || string.Equals(h.Trim().TrimEnd('.'), host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
    }

    private static IChatClient OpenAi(HttpClient client, Uri endpoint, string? apiKey, string model, TimeSpan timeout)
    {
        var settings = new OpenAIClientOptions
        {
            Endpoint = endpoint,
            Transport = new HttpClientPipelineTransport(client),
            NetworkTimeout = timeout,
            RetryPolicy = new ClientRetryPolicy(maxRetries: 1),
        };

        // A local server such as Ollama takes no key, but the client library wants one.
        var credential = new ApiKeyCredential(string.IsNullOrWhiteSpace(apiKey) ? "none" : apiKey);
        return new OpenAI.Chat.ChatClient(model, credential, settings).AsIChatClient();
    }

    private static IChatClient Anthropic(HttpClient client, AiConnection connection, string model, TimeSpan timeout)
    {
        // The key in Nabu's settings is always set (AiConnection.Check), so the library never looks for one in the
        // server's environment or a profile on disk.
        var anthropic = new AnthropicClient
        {
            ApiKey = connection.ApiKey,
            HttpClient = client,
            Timeout = timeout,
            MaxRetries = 1,
            BaseUrl = string.IsNullOrWhiteSpace(connection.Endpoint) ? global::Anthropic.Core.EnvironmentUrl.Production : connection.Endpoint.Trim(),
        };

        return anthropic.AsIChatClient(model, defaultMaxOutputTokens: 8000);
    }

    private static Uri WithSlash(Uri uri) => uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");

    internal sealed class AddressException(string host) : IOException($"The AI endpoint's host {host} is not on a public address.");
}
