using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Ai;

/// <summary>Where a prompt template came from.</summary>
public enum AiPromptSource
{
    /// <summary>Nabu's own, shipped with this version.</summary>
    Nabu,

    /// <summary>A file in the server's <c>AI:PromptsPath</c> folder.</summary>
    Server,

    /// <summary>The workspace's own wording, from its AI settings.</summary>
    Workspace,
}

/// <summary>
/// AI-02 (ADR 0062): a prompt template: what the AI is told (<see cref="System"/>) and asked (<see cref="User"/>), with
/// <c>{{name}}</c> placeholders.
/// </summary>
public sealed record AiPromptTemplate(string Name, int Version, AiPromptSource Source, string System, string User)
{
    /// <summary>How the usage table names it: <c>step-text@1</c>, or <c>step-text@server</c> or <c>@workspace</c> when overridden.</summary>
    public string Label => Source == AiPromptSource.Nabu
        ? string.Create(CultureInfo.InvariantCulture, $"{Name}@{Version}")
        : $"{Name}@{Source.ToString().ToLowerInvariant()}";
}

/// <summary>
/// AI-02 (ADR 0062): the prompt templates. Nabu's own are versioned text files built into the server
/// (<c>Ai/Prompts/{name}.txt</c>, starting with <c>version: N</c>); a file of the same name in <c>AI:PromptsPath</c>
/// replaces one for the whole server, and a workspace's Owners and Admins can replace one for their workspace.
/// A template has a <c>[system]</c> part and a <c>[user]</c> part.
/// </summary>
public sealed class AiPrompts(NabuDbContext db, IOptionsMonitor<AiOptions> options)
{
    public const string StepText = "step-text";
    public const string GuideOverview = "guide-overview";
    public const string Tips = "tips";
    public const string ControlLabel = "control-label";
    public const string Document = "document";

    public static IReadOnlyList<string> Names { get; } = [StepText, GuideOverview, Tips, ControlLabel, Document];

    private static readonly Dictionary<string, AiPromptTemplate> Builtin = Names.ToDictionary(n => n, n => Parse(n, Read(n), AiPromptSource.Nabu, 0)!, StringComparer.Ordinal);

    /// <summary>Nabu's own template <paramref name="name"/>.</summary>
    public static AiPromptTemplate Default(string name) => Builtin[name];

    /// <summary>The template a workspace uses: its own wording, else the server's, else Nabu's.</summary>
    public async Task<AiPromptTemplate> ForWorkspaceAsync(Guid workspaceId, string name, CancellationToken cancellationToken)
    {
        var own = await db.AiPromptOverrides.AsNoTracking()
            .Where(o => o.WorkspaceId == workspaceId && o.Name == name)
            .Select(o => o.Template)
            .SingleOrDefaultAsync(cancellationToken);
        return (own is null ? null : Parse(name, own, AiPromptSource.Workspace, Default(name).Version)) ?? ForServer(name);
    }

    /// <summary>The template the server uses: a file in <c>AI:PromptsPath</c>, else Nabu's.</summary>
    public AiPromptTemplate ForServer(string name)
    {
        var folder = options.CurrentValue.PromptsPath;
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var file = Path.Combine(folder, name + ".txt");
            if (File.Exists(file) && Parse(name, File.ReadAllText(file, Encoding.UTF8), AiPromptSource.Server, Default(name).Version) is { } server)
            {
                return server;
            }
        }

        return Default(name);
    }

    /// <summary>
    /// Reads a template; null when it has no <c>[system]</c> and <c>[user]</c> parts. An override without a
    /// <c>version:</c> line takes <paramref name="fallbackVersion"/>.
    /// </summary>
    public static AiPromptTemplate? Parse(string name, string text, AiPromptSource source, int fallbackVersion)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var version = fallbackVersion;
        var system = new StringBuilder();
        var user = new StringBuilder();
        StringBuilder? current = null;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (current is null && trimmed.StartsWith("version:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(trimmed["version:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            {
                version = number;
            }
            else if (string.Equals(trimmed, "[system]", StringComparison.OrdinalIgnoreCase))
            {
                current = system;
            }
            else if (string.Equals(trimmed, "[user]", StringComparison.OrdinalIgnoreCase))
            {
                current = user;
            }
            else
            {
                current?.Append(line).Append('\n');
            }
        }

        return system.Length == 0 || user.Length == 0 ? null : new AiPromptTemplate(name, version, source, system.ToString().Trim(), user.ToString().Trim());
    }

    /// <summary>Fills the <c>{{name}}</c> placeholders of <paramref name="template"/>; unknown ones become empty.</summary>
    public static string Fill(string template, IReadOnlyDictionary<string, AiText> values)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(values);
        var result = new StringBuilder(template.Length);
        var at = 0;
        while (at < template.Length)
        {
            var start = template.IndexOf("{{", at, StringComparison.Ordinal);
            var end = start < 0 ? -1 : template.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (start < 0 || end < 0)
            {
                result.Append(template, at, template.Length - at);
                break;
            }

            result.Append(template, at, start - at);
            var key = template[(start + 2)..end].Trim();
            if (values.TryGetValue(key, out var value))
            {
                result.Append(value.Value);
            }

            at = end + 2;
        }

        return result.ToString();
    }

    private static string Read(string name)
    {
        using var stream = typeof(AiPrompts).Assembly.GetManifestResourceStream($"Nabu.Ai.Prompts.{name}.txt")
            ?? throw new InvalidOperationException($"The prompt template {name} is missing from the build.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
