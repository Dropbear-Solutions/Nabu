using System.Diagnostics.CodeAnalysis;

namespace Nabu.Recorder.Core.Settings;

/// <summary>
/// DSK-01, DSK-11: a global hotkey, written as Windows shows it: <c>Ctrl+Shift+F9</c>. At least one of Ctrl, Alt and
/// Windows (<c>Win</c>) is required, so a hotkey is never a key someone types as text. <see cref="Key"/> is a letter, a
/// digit, <c>F1</c> to <c>F24</c>, or one of <see cref="NamedKeys"/>.
/// </summary>
public sealed record Hotkey(bool Ctrl, bool Alt, bool Shift, bool Win, string Key)
{
    public static IReadOnlyList<string> NamedKeys { get; } =
        ["Space", "Enter", "Tab", "Escape", "Insert", "Delete", "Home", "End", "PageUp", "PageDown", "Up", "Down", "Left", "Right", "Pause", "PrintScreen"];

    /// <summary>Start or stop recording.</summary>
    public static Hotkey DefaultStartStop { get; } = new(Ctrl: true, Alt: false, Shift: true, Win: false, "F9");

    /// <summary>Pause or resume.</summary>
    public static Hotkey DefaultPause { get; } = new(Ctrl: true, Alt: false, Shift: true, Win: false, "F10");

    /// <summary>Take a screenshot step now.</summary>
    public static Hotkey DefaultScreenshot { get; } = new(Ctrl: true, Alt: false, Shift: true, Win: false, "F11");

    public static bool TryParse(string? text, [NotNullWhen(true)] out Hotkey? hotkey)
    {
        hotkey = null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 40)
        {
            return false;
        }

        bool ctrl = false, alt = false, shift = false, win = false;
        string? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL":
                    ctrl = true;
                    break;
                case "ALT":
                    alt = true;
                    break;
                case "SHIFT":
                    shift = true;
                    break;
                case "WIN" or "WINDOWS" or "META":
                    win = true;
                    break;
                default:
                    if (key is not null || KeyName(part) is not { } name)
                    {
                        return false;
                    }

                    key = name;
                    break;
            }
        }

        if (key is null || !(ctrl || alt || win))
        {
            return false;
        }

        hotkey = new Hotkey(ctrl, alt, shift, win, key);
        return true;
    }

    public override string ToString() =>
        string.Join('+', new[] { Ctrl ? "Ctrl" : null, Alt ? "Alt" : null, Shift ? "Shift" : null, Win ? "Win" : null, Key }.OfType<string>());

    private static string? KeyName(string part)
    {
        if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0]))
        {
            return part.ToUpperInvariant();
        }

        if (part.Length is 2 or 3 && (part[0] is 'F' or 'f') && int.TryParse(part.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture, out var f) && f is >= 1 and <= 24)
        {
            return "F" + f.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return NamedKeys.FirstOrDefault(k => string.Equals(k, part, StringComparison.OrdinalIgnoreCase));
    }
}
