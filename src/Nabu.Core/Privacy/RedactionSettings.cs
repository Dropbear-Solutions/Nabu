using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nabu.Core.Privacy;

/// <summary>PRV-07 (ADR 0043): what a workspace keeps of a screenshot's unredacted original. Stored as numbers: never renumber.</summary>
public enum OriginalsPolicy
{
    /// <summary>The original is kept, and only the workspace's Owners and Admins can see it. Nothing is flattened.</summary>
    KeepForAdmins = 0,

    /// <summary>Blurs and redactions are flattened into the only copy once reviewed (or after the review time); no original is kept.</summary>
    KeepNone = 1,
}

/// <summary>PRV-05 and CAP-16: what a workspace's own rule matches. Stored as numbers: never renumber.</summary>
public enum RedactionRuleKind
{
    /// <summary>A regular expression, matched in screenshots (after OCR) and in step text.</summary>
    Pattern = 0,

    /// <summary>
    /// A CSS selector, whose elements the browser extension blurs in every screenshot, on the person's computer before
    /// anything is uploaded, and whose text it leaves out of step text (PRV-05, ADR 0047).
    /// </summary>
    CssSelector = 1,

    /// <summary>
    /// PRV-05, DSK (ADR 0068): a window the desktop recorder blurs in every screenshot, on the person's computer before
    /// anything is uploaded, and whose title it leaves out of steps. It matches a window whose title contains it, ignoring
    /// case.
    /// </summary>
    WindowName = 2,

    /// <summary>CAP-16 (ADR 0046): a site where the browser extension never records (a <see cref="SitePatterns"/> pattern).</summary>
    BlockedSite = 3,

    /// <summary>CAP-16 (ADR 0046): a site the browser extension records on; with at least one, it records only on these.</summary>
    AllowedSite = 4,

    /// <summary>
    /// PRV-05, DSK (ADR 0068): a control the desktop recorder blurs in every screenshot, on the person's computer, and
    /// whose name and value it leaves out of steps. It matches a control whose UI Automation name or automation id is
    /// the same, ignoring case.
    /// </summary>
    ControlName = 5,
}

/// <summary>PRV-05 (ADR 0042): a workspace's own redaction rule, managed by its Owners and Admins.</summary>
public sealed class RedactionRule
{
    public const int NameMaxLength = 100;
    public const int ValueMaxLength = 500;

    /// <summary>The most rules a workspace can have: every pattern runs on every piece of text, each with its own time limit.</summary>
    public const int MaxPerWorkspace = 100;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public RedactionRuleKind Kind { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The pattern, selector or name.</summary>
    public string Value { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public DateTime CreatedUtc { get; set; }

    public Guid? CreatedById { get; set; }

    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// PRV-03 (ADR 0042): which detectors a workspace runs, stored as JSON on the workspace (null means these defaults).
/// <see cref="Enabled"/> turns automatic redaction off altogether; text masking (PRV-06) follows the same detectors.
/// </summary>
public sealed record RedactionSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static RedactionSettings Default { get; } = new();

    public bool Enabled { get; init; } = true;

    public bool Emails { get; init; } = true;

    public bool Phones { get; init; } = true;

    public bool CardNumbers { get; init; } = true;

    public bool Ibans { get; init; } = true;

    public bool ApiKeys { get; init; } = true;

    public IReadOnlyList<string> NationalIdFormats { get; init; } = NationalIds.DefaultFormats;

    /// <summary>
    /// PRV-04 (ADR 0047): everyone who records in the workspace with the browser extension does so in strict mode, which
    /// blurs what the detectors find on the person's computer, before anything is uploaded. Off by default; people can
    /// still turn it on for themselves.
    /// </summary>
    public bool StrictMode { get; init; }

    public static RedactionSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Default;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<RedactionSettings>(json, Json) ?? Default;
            var known = parsed.NationalIdFormats?.Where(f => NationalIds.Formats.Any(n => n.Name == f)).Distinct().ToList() ?? [];
            return parsed with { NationalIdFormats = known };
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The detectors to run with the workspace's enabled patterns; null when automatic redaction is off.</summary>
    public DetectionOptions? ToOptions(IEnumerable<CustomPattern> patterns) => !Enabled ? null : new DetectionOptions
    {
        Emails = Emails,
        Phones = Phones,
        CardNumbers = CardNumbers,
        Ibans = Ibans,
        ApiKeys = ApiKeys,
        NationalIdFormats = NationalIdFormats,
        CustomPatterns = [.. patterns],
    };
}
