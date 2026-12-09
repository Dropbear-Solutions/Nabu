using System.Globalization;
using System.Net;
using Nabu.Core.Guides;

namespace Nabu.Core.Generation;

/// <summary>A step's instruction as safe HTML and as plain text.</summary>
public sealed record StepText(string Html, string Text, bool NeedsReview);

/// <summary>What happened in one planned step, for writing its instruction.</summary>
public sealed record StepDescription
{
    public StepActionType ActionType { get; init; }

    public bool IsDoubleClick { get; init; }

    public EventTarget? Target { get; init; }

    /// <summary>Type: the text entered (null when masked).</summary>
    public string? Value { get; init; }

    public bool Masked { get; init; }

    public bool IsOneTimeCode { get; init; }

    /// <summary>Select: the chosen option.</summary>
    public string? Option { get; init; }

    /// <summary>A checkbox or radio toggle (a Click step): the new state.</summary>
    public bool? Checked { get; init; }

    public string? Url { get; init; }

    public string? PageTitle { get; init; }

    /// <summary>Key press (CAP-26): the combination.</summary>
    public KeyCombination? Keys { get; init; }

    /// <summary>Key press: the recorder's operating system, which names some keys differently (<c>mac</c>: Cmd, Option).</summary>
    public string? Platform { get; init; }

    /// <summary>Key press: how many times the key was pressed in a row.</summary>
    public int Presses { get; init; } = 1;

    /// <summary>
    /// DSK-01 (desktop recordings): the name of the app the step happened in, such as <c>Notepad</c>. Clicks name it
    /// ("Click the <b>Save</b> button in <b>Notepad</b>"); a window switch and an excluded app are about it.
    /// </summary>
    public string? App { get; init; }

    /// <summary>Key press (CAP-26): Enter in a text field submitted its form.</summary>
    public bool Submits { get; init; }
}

/// <summary>GEN-02: writes a step's instruction. The MVP uses templates only; AI rewriting may come later.</summary>
public interface IStepTextGenerator
{
    StepText Generate(StepDescription step);
}

/// <summary>
/// GEN-02: template-based instructions that need no AI, such as "Click the <b>Save</b> button", "Type "x" into
/// <b>Email</b>", "Press <b>Ctrl+S</b>" or "Switch to tab: <b>Reports</b>". Everything taken from the recorded page is
/// HTML-encoded. When the element has no usable name the text falls back to "Click here" and the step is flagged for
/// review; a screenshot taken on request is always flagged, since only the person knows why they took it.
/// <para>
/// DSK-01 to DSK-07 (ADR 0068): a desktop step names its app: "Click the <b>Save</b> button in <b>Notepad</b>",
/// "Switch to <b>Settings</b>", and "Used <b>KeePassXC</b>" for an app the recorder must not capture, which is flagged
/// for review since the person knows best what they did there.
/// </para>
/// <para>
/// L10N-03: each sentence is one template, translated whole (<see cref="ITextTemplates"/>), so the text is written in
/// the current UI culture: guide generation sets it to the language of the person who recorded. Names from the page
/// stay as they were recorded.
/// </para>
/// </summary>
public sealed class TemplateStepTextGenerator(ITextTemplates l) : IStepTextGenerator
{
    public const int MaxLabelLength = 80;
    public const int MaxShownValueLength = 120;

    /// <summary>English text, for tests and hosts without resources.</summary>
    public TemplateStepTextGenerator()
        : this(EnglishTextTemplates.Instance)
    {
    }

    public StepText Generate(StepDescription step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var label = Label(step.Target);
        return step.ActionType switch
        {
            StepActionType.Navigate => Navigate(step),
            StepActionType.Type => Type(step, label),
            StepActionType.Select => Select(step, label),
            StepActionType.KeyPress => Press(step),
            StepActionType.SwitchTab when step.App is not null => SwitchWindow(step),
            StepActionType.SwitchTab => SwitchTab(step),
            StepActionType.Screenshot => Screenshot(step),
            StepActionType.UsedApp => UsedApp(step),
            _ when step.Checked is not null => Toggle(step, label),
            _ => Click(step, label),
        };
    }

    /// <summary>
    /// CAP-26: a key combination as people write it, modifiers first: "Ctrl+Shift+S", "Esc", "Alt+Left"; on a Mac
    /// "Cmd+S" and "Option+Left" (in Apple's order: Ctrl, Option, Shift, Cmd). In English.
    /// </summary>
    public static string? KeyName(KeyCombination? keys, string? platform) => KeyName(keys, platform, EnglishTextTemplates.Instance);

    /// <summary>CAP-26, L10N-03: a key combination with the names of keys in the current UI culture ("Strg" in German).</summary>
    public static string? KeyName(KeyCombination? keys, string? platform, ITextTemplates l)
    {
        ArgumentNullException.ThrowIfNull(l);
        if (keys?.Key is not { Length: > 0 } key)
        {
            return null;
        }

        var mac = string.Equals(platform, "mac", StringComparison.OrdinalIgnoreCase);
        var parts = new List<string>(5);
        if (keys.Ctrl)
        {
            parts.Add(l["Ctrl"].Translated);
        }

        if (keys.Alt)
        {
            parts.Add(mac ? l["Option"].Translated : l["Alt"].Translated);
        }

        if (keys.Shift)
        {
            parts.Add(l["Shift"].Translated);
        }

        if (keys.Meta)
        {
            parts.Add(mac ? l["Cmd"].Translated : string.Equals(platform, "windows", StringComparison.OrdinalIgnoreCase) ? l["Win"].Translated : l["Meta"].Translated);
        }

        // The keys the recorder names (NAMED_KEYS in the extension's recorder); letters, digits and F1 to F12 stay as
        // they are. Delete and Insert are written "Del" and "Ins", as on many keyboards, so that a translator never
        // mistakes them for the Delete and Insert buttons.
        parts.Add(key switch
        {
            "Escape" => l["Esc"].Translated,
            "Enter" => l["Enter"].Translated,
            "Tab" => l["Tab"].Translated,
            "Backspace" => l["Backspace"].Translated,
            "Delete" => l["Del"].Translated,
            "Insert" => l["Ins"].Translated,
            "Home" => l["Home"].Translated,
            "End" => l["End"].Translated,
            "ArrowUp" => l["Up"].Translated,
            "ArrowDown" => l["Down"].Translated,
            "ArrowLeft" => l["Left"].Translated,
            "ArrowRight" => l["Right"].Translated,
            "PageUp" => l["Page Up"].Translated,
            "PageDown" => l["Page Down"].Translated,
            _ => key,
        });
        return string.Join('+', parts);
    }

    /// <summary>The element's name: its accessible name, else its text; whitespace collapsed, at most 80 characters.</summary>
    public static string? Label(EventTarget? target) => Clean(target?.Label) ?? Clean(target?.Text);

    /// <summary>The ARIA role of an element, explicit or implied by its tag.</summary>
    public static string? Role(EventTarget? target)
    {
        if (target is null)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(target.Role))
        {
            return target.Role;
        }

        return target.Tag switch
        {
            "a" => "link",
            "button" => "button",
            "select" => "combobox",
            "textarea" => "textbox",
            "input" => target.InputType switch
            {
                "submit" or "button" or "reset" or "image" => "button",
                "checkbox" => "checkbox",
                "radio" => "radio",
                _ => "textbox",
            },
            _ => null,
        };
    }

    private StepText Click(StepDescription step, string? label)
    {
        if (Clean(step.App) is { } app)
        {
            return DesktopClick(step, label, app);
        }

        if (label is null)
        {
            return Write(step.IsDoubleClick ? l["Double-click here"] : l["Click here"], review: true);
        }

        if (step.IsDoubleClick)
        {
            return Write(l["Double-click {0}"], review: false, Value.Bold(label));
        }

        var template = Role(step.Target) switch
        {
            "button" => l["Click the {0} button"],
            "link" => l["Click the {0} link"],
            "tab" => l["Click the {0} tab"],
            _ => l["Click {0}"],
        };
        return Write(template, review: false, Value.Bold(label));
    }

    /// <summary>DSK-02: a click in a desktop app, which the sentence names: "Click the <b>Save</b> button in <b>Notepad</b>".</summary>
    private StepText DesktopClick(StepDescription step, string? label, string app)
    {
        if (label is null)
        {
            return Write(step.IsDoubleClick ? l["Double-click in {0}"] : l["Click in {0}"], review: true, Value.Bold(app));
        }

        if (step.IsDoubleClick)
        {
            return Write(l["Double-click {0} in {1}"], review: false, Value.Bold(label), Value.Bold(app));
        }

        var template = Role(step.Target) switch
        {
            "button" => l["Click the {0} button in {1}"],
            "link" => l["Click the {0} link in {1}"],
            "tab" => l["Click the {0} tab in {1}"],
            "menuitem" => l["Click the {0} menu item in {1}"],
            _ => l["Click {0} in {1}"],
        };
        return Write(template, review: false, Value.Bold(label), Value.Bold(app));
    }

    private StepText Type(StepDescription step, string? label)
    {
        if (step.Masked)
        {
            return (step.IsOneTimeCode, label) switch
            {
                (true, null) => Write(l["Enter the one-time code"], review: true),
                (true, _) => Write(l["Enter the one-time code in {0}"], review: false, Value.Bold(label)),
                (false, null) => Write(l["Enter your password"], review: true),
                (false, _) => Write(l["Enter your password in {0}"], review: false, Value.Bold(label)),
            };
        }

        if (string.IsNullOrEmpty(step.Value))
        {
            return label is null
                ? Write(l["Clear the field"], review: true)
                : Write(l["Clear {0}"], review: false, Value.Bold(label));
        }

        var value = Value.Plain(Shorten(step.Value.ReplaceLineEndings(" "), MaxShownValueLength));
        return label is null
            ? Write(l["Type \"{0}\" into the field"], review: true, value)
            : Write(l["Type \"{0}\" into {1}"], review: false, value, Value.Bold(label));
    }

    private StepText Select(StepDescription step, string? label)
    {
        var option = Clean(step.Option);
        return (option, label) switch
        {
            (null, null) => Write(l["Choose an option"], review: true),
            (null, _) => Write(l["Choose an option from {0}"], review: true, Value.Bold(label)),
            (_, null) => Write(l["Select {0}"], review: true, Value.Bold(option)),
            _ => Write(l["Select {0} from {1}"], review: false, Value.Bold(option), Value.Bold(label)),
        };
    }

    private StepText Toggle(StepDescription step, string? label)
    {
        if (Role(step.Target) == "radio")
        {
            return label is null
                ? Write(l["Select the option"], review: true)
                : Write(l["Select {0}"], review: false, Value.Bold(label));
        }

        return (step.Checked == true, label) switch
        {
            (true, null) => Write(l["Check the checkbox"], review: true),
            (true, _) => Write(l["Check {0}"], review: false, Value.Bold(label)),
            (false, null) => Write(l["Uncheck the checkbox"], review: true),
            (false, _) => Write(l["Uncheck {0}"], review: false, Value.Bold(label)),
        };
    }

    private StepText Navigate(StepDescription step)
    {
        var url = Uri.TryCreate(step.Url, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" ? parsed : null;
        var title = Clean(step.PageTitle) ?? (url is null ? null : Shorten(url.Host + url.AbsolutePath.TrimEnd('/'), MaxLabelLength));
        if (title is null)
        {
            return Write(l["Go to the next page"], review: true);
        }

        return Write(l["Go to {0}"], review: false, url is null ? Value.Bold(title) : Value.Link(title, url));
    }

    /// <summary>CAP-26: "Press <b>Ctrl+S</b>", "Press <b>Tab</b> 3 times", or "Press <b>Enter</b> to submit".</summary>
    private StepText Press(StepDescription step)
    {
        if (KeyName(step.Keys, step.Platform, l) is not { } name)
        {
            return Write(l["Press a key"], review: true);
        }

        if (step.Submits)
        {
            return Write(l["Press {0} to submit"], review: false, Value.Bold(name));
        }

        return step.Presses > 1
            ? Write(l["Press {0} {1} times"], review: false, Value.Bold(name), Value.Plain(step.Presses.ToString(CultureInfo.CurrentCulture)))
            : Write(l["Press {0}"], review: false, Value.Bold(name));
    }

    /// <summary>CAP-11: "Switch to tab: <b>Reports</b>", named after the page in the tab.</summary>
    private StepText SwitchTab(StepDescription step) =>
        PageName(step) is { } title
            ? Write(l["Switch to tab: {0}"], review: false, Value.Bold(title))
            : Write(l["Switch to another tab"], review: true);

    /// <summary>DSK-01: "Switch to <b>Settings</b>", named after the app the person moved to.</summary>
    private StepText SwitchWindow(StepDescription step) =>
        Clean(step.App) is { } app
            ? Write(l["Switch to {0}"], review: false, Value.Bold(app))
            : Write(l["Switch to another window"], review: true);

    /// <summary>
    /// DSK-07: "Used <b>KeePassXC</b>": an app the recorder must not capture, with no screenshot. Flagged for review, as
    /// only the person knows what they did there.
    /// </summary>
    private StepText UsedApp(StepDescription step) =>
        Clean(step.App) is { } app
            ? Write(l["Used {0}"], review: true, Value.Bold(app))
            : Write(l["Used another app"], review: true);

    /// <summary>CAP-12: a screenshot taken on request. Only the person knows why, so it is flagged for them to describe.</summary>
    private StepText Screenshot(StepDescription step) =>
        PageName(step) is { } title
            ? Write(l["Look at {0}"], review: true, Value.Bold(title))
            : Write(l["Look at the page"], review: true);

    /// <summary>The page's title, else its address without the scheme.</summary>
    private static string? PageName(StepDescription step)
    {
        var url = Uri.TryCreate(step.Url, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" ? parsed : null;
        return Clean(step.PageTitle) ?? (url is null ? null : Shorten(url.Host + url.AbsolutePath.TrimEnd('/'), MaxLabelLength));
    }

    /// <summary>
    /// The template filled in twice, as HTML (the template encoded, the values as markup) and as text. A translation
    /// whose placeholders are broken must not stop a guide being written: the English template is used instead.
    /// </summary>
    private static StepText Write(TextTemplate template, bool review, params Value[] values)
    {
        var filled = Fill(template.Translated, values) ?? Fill(template.English, values)
            ?? throw new FormatException($"The template \"{template.English}\" does not fit its {values.Length} value(s).");
        return new StepText($"<p>{filled.Html}</p>", filled.Text, review);
    }

    private static (string Html, string Text)? Fill(string template, Value[] values)
    {
        try
        {
            return (
                string.Format(CultureInfo.CurrentCulture, WebUtility.HtmlEncode(template), [.. values.Select(v => (object)v.Html)]),
                string.Format(CultureInfo.CurrentCulture, template, [.. values.Select(v => (object)v.Text)]));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Any(char.IsLetterOrDigit) ? Shorten(collapsed, MaxLabelLength) : null;
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    /// <summary>A value put into a template, from the recorded page: as text, and as HTML.</summary>
    private readonly record struct Value(string Text, string Html)
    {
        public static Value Plain(string text) => new(text, WebUtility.HtmlEncode(text));

        public static Value Bold(string text) => new(text, $"<strong>{WebUtility.HtmlEncode(text)}</strong>");

        public static Value Link(string text, Uri url) =>
            new(text, $"<a href=\"{WebUtility.HtmlEncode(url.AbsoluteUri)}\">{WebUtility.HtmlEncode(text)}</a>");
    }
}
