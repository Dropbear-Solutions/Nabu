using System.ComponentModel.DataAnnotations;
using Nabu.Core.Ai;

namespace Nabu.Infrastructure.Ai;

/// <summary>
/// AI-01 and AI-07 (ADR 0062): the <c>AI</c> settings, the server operator's to choose. AI is off unless
/// <see cref="Enabled"/> is true; then each workspace's Owners and Admins still have to turn it on for their workspace.
/// </summary>
public sealed class AiOptions : IValidatableObject
{
    public const string SectionName = "AI";

    /// <summary>Whether this server may use AI at all. Off: no AI controls anywhere and no AI calls.</summary>
    public bool Enabled { get; set; }

    /// <summary>Whether workspaces may use a provider of their own (with their own key) instead of <see cref="Default"/>.</summary>
    public bool AllowWorkspaceProviders { get; set; } = true;

    /// <summary>The most tokens (sent and received) a workspace may use in a calendar month (UTC); a workspace may set less.</summary>
    [Range(0, long.MaxValue)]
    public long MonthlyTokenLimitPerWorkspace { get; set; } = 2_000_000;

    /// <summary>The server's provider, used by workspaces that do not bring their own.</summary>
    public AiProviderOptions Default { get; set; } = new();

    /// <summary>How long one AI call may take, in seconds.</summary>
    [Range(5, 900)]
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Host names a workspace's own provider may reach on a private or loopback network, such as an Ollama server on the
    /// company network. Every other workspace endpoint must be on a public address (SSRF defence, as for webhooks); the
    /// server's own provider (<see cref="Default"/>) is the operator's and is not checked.
    /// </summary>
    public List<string> AllowedPrivateHosts { get; set; } = [];

    /// <summary>A folder whose <c>{name}.txt</c> files replace Nabu's prompt templates on this server (workspaces can still override them).</summary>
    public string? PromptsPath { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enum.IsDefined(Default.Provider))
        {
            yield return new ValidationResult($"AI:Default:Provider is '{Default.Provider}'. Use None, OpenAiCompatible, AzureOpenAi or Anthropic.", [nameof(Default)]);
        }

        if (!Enabled)
        {
            yield break;
        }

        if (Default.Provider is not AiProvider.None && AiConnection.Check(Default.Provider, Default.Endpoint, Default.Model, Default.ApiKey) is { } problem)
        {
            yield return new ValidationResult($"AI:Default: {problem}", [nameof(Default)]);
        }

        if (!string.IsNullOrWhiteSpace(PromptsPath) && !Directory.Exists(PromptsPath))
        {
            yield return new ValidationResult($"AI:PromptsPath '{PromptsPath}' is not a folder.", [nameof(PromptsPath)]);
        }
    }
}

/// <summary>AI-01: one provider's settings.</summary>
public sealed class AiProviderOptions
{
    public AiProvider Provider { get; set; } = AiProvider.None;

    /// <summary>
    /// The service's address. OpenAI-compatible: its base URL ending in <c>/v1</c>, such as <c>http://ollama:11434/v1</c>
    /// (empty: OpenAI's own). Azure OpenAI: the resource's address, such as <c>https://contoso.openai.azure.com</c>.
    /// Anthropic: empty for Anthropic's own.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>The chat model, or for Azure OpenAI the deployment's name.</summary>
    public string? Model { get; set; }

    /// <summary>AI-04: the model that reads screenshots; the chat model when empty.</summary>
    public string? VisionModel { get; set; }

    /// <summary>The key. A secret: set it only through an environment variable, a Docker secret or user-secrets.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>AI-01: everything needed to reach one provider, from the server's settings or a workspace's.</summary>
public sealed record AiConnection(AiProvider Provider, string? Endpoint, string Model, string? VisionModel, string? ApiKey, bool WorkspaceOwned)
{
    /// <summary>The model that reads screenshots (AI-04).</summary>
    public string ImageModel => string.IsNullOrWhiteSpace(VisionModel) ? Model : VisionModel;

    /// <summary>What is wrong with these settings, in English for the log and the options check, or null.</summary>
    public static string? Check(AiProvider provider, string? endpoint, string? model, string? apiKey)
    {
        if (provider is AiProvider.None)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            return "a model is required.";
        }

        if (!string.IsNullOrWhiteSpace(endpoint)
            && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo)))
        {
            return "the endpoint must be an http:// or https:// address without a user name or password.";
        }

        return provider switch
        {
            AiProvider.AzureOpenAi when string.IsNullOrWhiteSpace(endpoint) => "Azure OpenAI needs the resource's endpoint.",
            AiProvider.AzureOpenAi or AiProvider.Anthropic when string.IsNullOrWhiteSpace(apiKey) => "this provider needs an API key.",
            AiProvider.OpenAiCompatible when string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(apiKey) => "OpenAI itself needs an API key; for a local server such as Ollama, set the endpoint.",
            _ => null,
        };
    }
}
