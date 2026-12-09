using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nabu.Core.Generation;

/// <summary>What the extension observed (CAP-02 to CAP-06, CAP-10; event format version 2 adds the last three).</summary>
public enum RecordedEventType
{
    Click,
    DoubleClick,

    /// <summary>Committed text input (change or blur), never single keystrokes (CAP-04).</summary>
    Input,

    /// <summary>A choice in a <c>&lt;select&gt;</c>.</summary>
    Select,

    /// <summary>A checkbox or radio button toggled.</summary>
    Check,

    /// <summary>A full page load or SPA route change (CAP-06).</summary>
    Navigate,

    /// <summary>
    /// CAP-26 (version 2): a key combination with Ctrl, Alt or Meta, or Enter, Escape or Tab outside a text field, or
    /// Enter that submitted a form from a text field (<see cref="RecordedEvent.Submits"/>). Never kept for a password
    /// field (PRV-01).
    /// </summary>
    KeyPress,

    /// <summary>CAP-11 (version 2): the person moved to another tab or window; the page is the one they moved to.</summary>
    SwitchTab,

    /// <summary>CAP-12 (version 2): a screenshot the person asked for, with no action of its own.</summary>
    Screenshot,
}

/// <summary>A rectangle in CSS pixels of the page's viewport.</summary>
public sealed record CssRect(double X, double Y, double Width, double Height);

/// <summary>A size in CSS pixels.</summary>
public sealed record CssSize(double Width, double Height);

/// <summary>CAP-03: the element an event happened on.</summary>
public sealed record EventTarget
{
    public string? Tag { get; init; }

    /// <summary>ARIA role, explicit or implied.</summary>
    public string? Role { get; init; }

    /// <summary>Accessible name: aria-label, label[for], text, title or placeholder.</summary>
    public string? Label { get; init; }

    public string? Text { get; init; }

    public string? Selector { get; init; }

    /// <summary>The <c>type</c> of an input element, such as <c>text</c>, <c>password</c> or <c>checkbox</c>.</summary>
    public string? InputType { get; init; }

    public string? Autocomplete { get; init; }

    public CssRect? BoundingBox { get; init; }
}

/// <summary>
/// CAP-26: a key and the modifiers held with it. <see cref="Key"/> is a letter or digit (upper case), one of a few
/// punctuation keys, or a named key such as <c>Enter</c> or <c>F5</c>: never a character a person typed as text.
/// </summary>
public sealed record KeyCombination
{
    public string? Key { get; init; }

    public bool Ctrl { get; init; }

    public bool Alt { get; init; }

    public bool Shift { get; init; }

    /// <summary>The Command key on a Mac, the Windows key elsewhere.</summary>
    public bool Meta { get; init; }

    /// <summary>Ctrl, Alt or Meta is held: a shortcut, rather than a key that moves through a page.</summary>
    [JsonIgnore]
    public bool HasCommandModifier => Ctrl || Alt || Meta;
}

/// <summary>
/// One event as uploaded by the extension (JSON), after the server has validated it and removed anything it must never
/// store (PRV-01). Version 1 (<see cref="CurrentVersion"/>) is what v0.1 extensions send to
/// <c>POST /recordings/{id}/steps</c>, numbered by <see cref="Sequence"/>. Version 2 (<see cref="Version2"/>, recording
/// API v1.1, ADR 0045) is sent with the step's id in the address and its place in <see cref="Order"/>, and adds key
/// presses, tab switches and screenshots taken on request.
/// </summary>
public sealed record RecordedEvent
{
    public const int CurrentVersion = 1;
    public const int Version2 = 2;
    public const int MaxSequence = 9_999;

    /// <summary>Version 2: the highest order a client may give an event (orders may have gaps, left by deleted steps).</summary>
    public const int MaxOrder = 999_999;
    public const int MaxLabelLength = 200;

    /// <summary>CAP-26: the punctuation keys a key press may have, as printed on a US keyboard.</summary>
    private const string PunctuationKeys = ",./;'[]\\-=`";

    /// <summary>CAP-26: the named keys a key press may have.</summary>
    private static readonly HashSet<string> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Enter", "Escape", "Tab", "Space", "Backspace", "Delete", "Insert", "Home", "End", "PageUp", "PageDown",
        "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10",
        "F11", "F12",
    };

    private static readonly JsonSerializerOptions Json = CreateJsonOptions();

    public int Version { get; init; } = CurrentVersion;

    /// <summary>
    /// Order of the event within the recording, from the extension. Version 1: 1..n, and the event's identity (uploads
    /// are idempotent per sequence). Version 2: the same as <see cref="Order"/>.
    /// </summary>
    public int Sequence { get; init; }

    /// <summary>Version 2: the event's place in the recording, as the client sent it (gaps allowed).</summary>
    public int? Order { get; init; }

    public RecordedEventType Type { get; init; }

    public DateTimeOffset Timestamp { get; init; }

    public string? Url { get; init; }

    public string? Title { get; init; }

    public CssSize? Viewport { get; init; }

    public double DevicePixelRatio { get; init; } = 1;

    public EventTarget? Target { get; init; }

    /// <summary>Input: the text entered. Always null for masked fields.</summary>
    public string? Value { get; init; }

    /// <summary>
    /// Input: the field is a password or one-time-code field, so its value was not recorded. Key press: the key was
    /// pressed in such a field, so the combination was not kept.
    /// </summary>
    public bool Masked { get; init; }

    /// <summary>Select: the label of the chosen option.</summary>
    public string? Option { get; init; }

    /// <summary>Check: the new state.</summary>
    public bool? Checked { get; init; }

    /// <summary>Key press (CAP-26): the combination. Null when it was pressed in a password field, or is not one Nabu keeps.</summary>
    public KeyCombination? Keys { get; init; }

    /// <summary>The recorder's operating system, such as <c>mac</c> or <c>windows</c>, which names keys differently.</summary>
    public string? Platform { get; init; }

    /// <summary>
    /// CAP-26 (version 2): Enter, on its own, pressed in a text field submitted the field's form ("Press Enter to
    /// submit"). Kept only for such a key press.
    /// </summary>
    public bool Submits { get; init; }

    /// <summary>
    /// CAP-14 (version 2, ADR 0076): a click into a frame the extension could not get into (another site's frame the
    /// browser would not let it reach). The target is the frame element; what was done inside the frame is not known,
    /// which the editor says on the step. Kept only for a click.
    /// </summary>
    public bool FrameNotReached { get; init; }

    /// <summary>
    /// PRV-01: password, new-password, current-password and one-time-code fields. Their values are dropped on the
    /// server even if a client sends them.
    /// </summary>
    [JsonIgnore]
    public bool IsSensitiveField => Masked || IsSensitive(Target);

    /// <summary>Whether the field is a one-time-code field (the text says "code" rather than "password").</summary>
    [JsonIgnore]
    public bool IsOneTimeCode => Target?.Autocomplete?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("one-time-code", StringComparer.OrdinalIgnoreCase) == true;

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Reads an event the server stored earlier (already validated).</summary>
    public static RecordedEvent FromStoredJson(string json) =>
        JsonSerializer.Deserialize<RecordedEvent>(json, Json) ?? throw new JsonException("The stored event is empty.");

    /// <summary>
    /// Validates an uploaded event of format version 1 (<c>POST /recordings/{id}/steps</c>, v0.1 extensions) and returns
    /// the version that may be stored: strings trimmed and capped, a value only on text input and never for a
    /// sensitive field (PRV-01).
    /// </summary>
    public static bool TryParse(string? json, [NotNullWhen(true)] out RecordedEvent? result, [NotNullWhen(false)] out string? error) =>
        TryParse(json, CurrentVersion, out result, out error);

    /// <summary>
    /// Validates an uploaded event of format <paramref name="version"/>: 1 for the v0.1 endpoint, 2 for recording API
    /// v1.1 (ADR 0045), whose events carry an <see cref="Order"/> instead of a sequence number and may also be key
    /// presses, tab switches or screenshots. Nothing typed into a password field is kept, whatever the client sent.
    /// </summary>
    public static bool TryParse(string? json, int version, [NotNullWhen(true)] out RecordedEvent? result, [NotNullWhen(false)] out string? error)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16_000)
        {
            error = "Send the event as JSON of at most 16,000 characters.";
            return false;
        }

        RecordedEvent? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<RecordedEvent>(json, Json);
        }
        catch (JsonException)
        {
            error = "The event is not valid JSON or has an unknown type.";
            return false;
        }

        if (parsed is null)
        {
            error = "The event is empty.";
            return false;
        }

        if (version is not (CurrentVersion or Version2) || parsed.Version != version)
        {
            error = $"Event version {parsed.Version} is not supported here; send version {version}.";
            return false;
        }

        if (version == Version2)
        {
            if (parsed.Order is not (>= 1 and <= MaxOrder))
            {
                error = $"The event's order must be between 1 and {MaxOrder}.";
                return false;
            }

            parsed = parsed with { Sequence = parsed.Order.Value };
        }
        else if (parsed.Sequence is < 0 or > MaxSequence || parsed.Type is RecordedEventType.KeyPress or RecordedEventType.SwitchTab or RecordedEventType.Screenshot)
        {
            // Version 1 is exactly what v0.1 extensions send: the newer kinds of event need version 2.
            error = "The event's sequence number or type is not valid.";
            return false;
        }

        if (!Enum.IsDefined(parsed.Type))
        {
            error = "The event's sequence number or type is not valid.";
            return false;
        }

        if (!(parsed.DevicePixelRatio is > 0 and <= 10) || !IsSane(parsed.Viewport) || !IsSane(parsed.Target?.BoundingBox))
        {
            error = "The event's sizes are not valid.";
            return false;
        }

        var sensitive = parsed.IsSensitiveField;
        var pageOnly = parsed.Type is RecordedEventType.SwitchTab or RecordedEventType.Screenshot;
        result = parsed with
        {
            Order = version == Version2 ? parsed.Order : null,
            Url = Cap(parsed.Url, 2048),
            Title = Cap(parsed.Title, 512),

            // A sensitive field's text is never kept either, in case a client put the value there. A tab switch or a
            // screenshot is about a page, not an element.
            Target = parsed.Target is null || pageOnly ? null : CleanTarget(parsed.Target, sensitive),
            Value = parsed.Type == RecordedEventType.Input && !sensitive ? Cap(parsed.Value, 1000, trim: false) : null,
            Masked = parsed.Type is RecordedEventType.Input or RecordedEventType.KeyPress && sensitive,
            Option = parsed.Type == RecordedEventType.Select ? Cap(parsed.Option, MaxLabelLength) : null,
            Checked = parsed.Type == RecordedEventType.Check ? parsed.Checked : null,

            // PRV-01: never a key pressed in a password field (on a Mac, Option and a letter types a character), and
            // only keys from the list, since anything else might be text.
            Keys = parsed.Type == RecordedEventType.KeyPress && !sensitive ? CleanKeys(parsed.Keys) : null,
            Platform = Cap(parsed.Platform, 20)?.ToLowerInvariant(),
            FrameNotReached = version == Version2 && parsed.FrameNotReached && parsed.Type == RecordedEventType.Click,
            Submits = version == Version2 && parsed.Submits && parsed.Type == RecordedEventType.KeyPress && !sensitive
                && parsed.Keys is { Key: "Enter", HasCommandModifier: false, Shift: false },
        };
        error = null;
        return true;
    }

    /// <summary>
    /// CAP-26: a key combination that is safe to keep: a key from the list (a letter or digit in upper case, one of a few
    /// punctuation keys, or a named key) with Ctrl, Alt or Meta, or Enter, Escape or Tab on their own (Shift may be
    /// added to either). Null for anything else.
    /// </summary>
    public static KeyCombination? CleanKeys(KeyCombination? keys)
    {
        if (keys?.Key is not { Length: > 0 } key)
        {
            return null;
        }

        string? name = null;
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
        {
            name = key.ToUpperInvariant();
        }
        else if (key.Length == 1 && PunctuationKeys.Contains(key[0], StringComparison.Ordinal))
        {
            name = key;
        }
        else if (NamedKeys.TryGetValue(key, out var named))
        {
            name = named;
        }

        return name is not null && (keys.HasCommandModifier || name is "Enter" or "Escape" or "Tab") ? keys with { Key = name } : null;
    }

    private static bool IsSensitive(EventTarget? target)
    {
        if (target is null)
        {
            return false;
        }

        if (string.Equals(target.InputType, "password", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var tokens = target.Autocomplete?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        return tokens.Any(t => t.Equals("current-password", StringComparison.OrdinalIgnoreCase)
            || t.Equals("new-password", StringComparison.OrdinalIgnoreCase)
            || t.Equals("one-time-code", StringComparison.OrdinalIgnoreCase));
    }

    private static EventTarget CleanTarget(EventTarget target, bool sensitive) => target with
    {
        Tag = Cap(target.Tag, 50)?.ToLowerInvariant(),
        Role = Cap(target.Role, 50)?.ToLowerInvariant(),
        Label = Cap(target.Label, MaxLabelLength),
        Text = sensitive ? null : Cap(target.Text, MaxLabelLength),
        Selector = Cap(target.Selector, 1000),
        InputType = Cap(target.InputType, 30)?.ToLowerInvariant(),
        Autocomplete = Cap(target.Autocomplete, 100),
    };

    private static bool IsSane(CssSize? size) =>
        size is null || (double.IsFinite(size.Width) && double.IsFinite(size.Height) && size.Width is >= 0 and <= 100_000 && size.Height is >= 0 and <= 100_000);

    private static bool IsSane(CssRect? rect) =>
        rect is null || (new[] { rect.X, rect.Y, rect.Width, rect.Height }.All(v => double.IsFinite(v) && Math.Abs(v) <= 1_000_000) && rect.Width >= 0 && rect.Height >= 0);

    private static string? Cap(string? value, int max, bool trim = true)
    {
        if (value is null)
        {
            return null;
        }

        var result = trim ? value.Trim() : value;
        result = new string([.. result.Where(c => !char.IsControl(c) || c is '\n' or '\t')]);
        if (result.Length > max)
        {
            result = result[..max];
        }

        return trim && result.Length == 0 ? null : result;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            MaxDepth = 8,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return options;
    }
}
