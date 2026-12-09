namespace Nabu.Core.Ai;

/// <summary>AI-01 (ADR 0062): the kinds of AI service Nabu can talk to.</summary>
public enum AiProvider
{
    /// <summary>No AI.</summary>
    None = 0,

    /// <summary>Any service with the OpenAI chat completions API: OpenAI itself, Ollama, LM Studio, vLLM and others.</summary>
    OpenAiCompatible = 1,

    /// <summary>Azure OpenAI, through its v1 API; the model is the deployment's name.</summary>
    AzureOpenAi = 2,

    /// <summary>Anthropic's Claude models, through Anthropic's own client library.</summary>
    Anthropic = 3,
}

/// <summary>AI-07 (ADR 0062): what an AI call was for, as the usage table and chart show it.</summary>
public enum AiFeature
{
    /// <summary>AI-02: clearer step text.</summary>
    StepText = 0,

    /// <summary>AI-03: the guide's title, description and summary.</summary>
    TitleAndDescription = 1,

    /// <summary>AI-05: tips, warnings and prerequisites.</summary>
    Tips = 2,

    /// <summary>AI-04: names for controls the recorder could not name, read from the screenshot.</summary>
    ControlLabels = 3,

    /// <summary>AI-06: a document made from guides.</summary>
    Document = 4,

    /// <summary>An admin's "Test the connection".</summary>
    ConnectionTest = 5,
}

/// <summary>
/// AI-01 and AI-07 (ADR 0062): a workspace's AI settings. AI is off for a workspace until an Owner or Admin turns it on,
/// and only works while the server allows AI at all (<c>AI:Enabled</c>). A workspace uses the server's provider unless
/// the server lets workspaces bring their own (<c>AI:AllowWorkspaceProviders</c>) and this one does.
/// </summary>
public sealed class WorkspaceAiSettings
{
    public const int EndpointMaxLength = 500;

    public const int ModelMaxLength = 200;

    public Guid WorkspaceId { get; set; }

    public bool Enabled { get; set; }

    /// <summary>Whether the workspace uses its own provider below instead of the server's.</summary>
    public bool UseOwnProvider { get; set; }

    public AiProvider Provider { get; set; }

    public string? Endpoint { get; set; }

    public string? Model { get; set; }

    /// <summary>AI-04: the model that reads screenshots; the chat model when empty.</summary>
    public string? VisionModel { get; set; }

    /// <summary>The workspace's API key, encrypted with Data Protection; never shown again once saved.</summary>
    public string? ProtectedApiKey { get; set; }

    /// <summary>A monthly token limit lower than the server's, or null for the server's.</summary>
    public long? MonthlyTokenLimit { get; set; }

    public DateTime UpdatedUtc { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

/// <summary>AI-07 (ADR 0062): one AI call, for the usage table, the chart and the monthly limit.</summary>
public sealed class AiUsage
{
    public long Id { get; set; }

    public Guid WorkspaceId { get; set; }

    /// <summary>Who asked; null once they are erased (USR-09).</summary>
    public Guid? UserId { get; set; }

    public AiFeature Feature { get; set; }

    public AiProvider Provider { get; set; }

    public string Model { get; set; } = string.Empty;

    /// <summary>The prompt template and its version, such as <c>step-text@1</c>, or <c>step-text@workspace</c> when overridden.</summary>
    public string Prompt { get; set; } = string.Empty;

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public int DurationMs { get; set; }

    public bool Succeeded { get; set; }

    public DateTime CreatedUtc { get; set; }

    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>AI-02, AI-03, AI-04 and AI-05: what a suggestion would change.</summary>
public enum AiSuggestionKind
{
    /// <summary>AI-02: a step's instruction, rewritten.</summary>
    StepText = 0,

    /// <summary>AI-03: the guide's title.</summary>
    Title = 1,

    /// <summary>AI-03: the guide's description.</summary>
    Description = 2,

    /// <summary>AI-03: a summary, added as a Note callout at the top of the guide.</summary>
    Summary = 3,

    /// <summary>AI-05: a tip, added as a Tip callout after a step.</summary>
    Tip = 4,

    /// <summary>AI-05: a warning, added as a Warning callout after a step.</summary>
    Warning = 5,

    /// <summary>AI-05: what is needed before starting, added as a Note callout at the top.</summary>
    Prerequisite = 6,

    /// <summary>AI-04: a step's instruction with the control's name, read from the screenshot.</summary>
    ControlLabel = 7,
}

public enum AiSuggestionStatus
{
    Pending = 0,
    Accepted = 1,
    Rejected = 2,
}

/// <summary>
/// AI-02 to AI-05 (ADR 0062): a change the AI proposes. Nothing is changed until someone who can edit the guide accepts
/// it; then Nabu keeps a version of the guide first (EDT-12) and applies it, unless what it would replace has changed.
/// </summary>
public sealed class AiSuggestion
{
    /// <summary>The longest text a suggestion holds: a guide's description (<see cref="Guides.Guide.DescriptionMaxLength"/>).</summary>
    public const int TextMaxLength = 20_000;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public Guid GuideId { get; set; }

    /// <summary>
    /// The suggestions made by one request share it. Accepting the first of them keeps a version of the guide (<see
    /// cref="Guides.GuideVersionKind.BeforeAiChange"/>); the others accepted after it need none of their own.
    /// </summary>
    public Guid BatchId { get; set; }

    /// <summary>The step whose text would change, or after which a callout would be added; null for the guide's own fields and the top.</summary>
    public Guid? StepId { get; set; }

    public AiSuggestionKind Kind { get; set; }

    /// <summary>The text it replaces, as it was when the suggestion was made (sanitised HTML; plain text for the title).</summary>
    public string? Before { get; set; }

    /// <summary>The suggested text (sanitised HTML; plain text for the title).</summary>
    public string After { get; set; } = string.Empty;

    public AiSuggestionStatus Status { get; set; }

    /// <summary>Who asked for it; null once they are erased.</summary>
    public Guid? CreatedByUserId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public Guid? DecidedByUserId { get; set; }

    public DateTime? DecidedUtc { get; set; }
}

/// <summary>AI-02 (ADR 0062): a workspace's own wording of one of Nabu's prompt templates.</summary>
public sealed class AiPromptOverride
{
    public const int TemplateMaxLength = 20000;

    public Guid WorkspaceId { get; set; }

    /// <summary>The template's name, such as <c>step-text</c>.</summary>
    public string Name { get; set; } = string.Empty;

    public string Template { get; set; } = string.Empty;

    /// <summary>The version of Nabu's template it was written from, so the settings page can say when Nabu's has moved on.</summary>
    public int BasedOnVersion { get; set; }

    public DateTime UpdatedUtc { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}
