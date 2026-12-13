namespace Nabu.Recorder.Core.Settings;

/// <summary>
/// DSK-05: the Windows virtual-key codes the recorder names, for shortcuts and hotkeys. Only keys with a name here are
/// ever reported, so a key someone types as text (a letter without Ctrl, Alt or Windows) is never seen as one.
/// </summary>
public static class VirtualKeys
{
    public const int Shift = 0x10;
    public const int Control = 0x11;
    public const int Menu = 0x12;
    public const int LeftShift = 0xA0;
    public const int RightShift = 0xA1;
    public const int LeftControl = 0xA2;
    public const int RightControl = 0xA3;
    public const int LeftMenu = 0xA4;
    public const int RightMenu = 0xA5;
    public const int LeftWindows = 0x5B;
    public const int RightWindows = 0x5C;

    private static readonly Dictionary<int, string> Names = new()
    {
        [0x08] = "Backspace",
        [0x09] = "Tab",
        [0x0D] = "Enter",
        [0x13] = "Pause",
        [0x1B] = "Escape",
        [0x20] = "Space",
        [0x21] = "PageUp",
        [0x22] = "PageDown",
        [0x23] = "End",
        [0x24] = "Home",
        [0x25] = "Left",
        [0x26] = "Up",
        [0x27] = "Right",
        [0x28] = "Down",
        [0x2C] = "PrintScreen",
        [0x2D] = "Insert",
        [0x2E] = "Delete",
    };

    private static readonly Dictionary<string, int> Codes = Names.ToDictionary(p => p.Value, p => p.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>The key's name, as <see cref="Hotkey"/> and the server's <c>keys.key</c> write it, or null for keys the recorder does not report.</summary>
    public static string? Name(int code) => code switch
    {
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)code).ToString(),
        >= 0x70 and <= 0x87 => "F" + (code - 0x6F).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => Names.GetValueOrDefault(code),
    };

    /// <summary>The virtual-key code of a key <see cref="Name(int)"/> names, or null.</summary>
    public static int? Code(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0]))
        {
            return char.ToUpperInvariant(name[0]);
        }

        if (name.Length is 2 or 3 && name[0] is 'F' or 'f'
            && int.TryParse(name.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var f) && f is >= 1 and <= 24)
        {
            return 0x6F + f;
        }

        return Codes.TryGetValue(name, out var code) ? code : null;
    }

    public static bool IsModifier(int code) => code is Shift or Control or Menu or LeftShift or RightShift or LeftControl or RightControl or LeftMenu or RightMenu or LeftWindows or RightWindows;
}
