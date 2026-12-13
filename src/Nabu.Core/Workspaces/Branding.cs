using System.Globalization;

namespace Nabu.Core.Workspaces;

/// <summary>
/// BRD-02 (ADR 0061): a workspace's brand colour, written <c>#rrggbb</c>, and the footer text of its exports. The
/// colour is used where it needs no contrast with the page (a rule, the fill behind a number whose digits take
/// <see cref="TextOn"/>) or, for text, made dark enough to read first (<see cref="ReadableOnWhite"/>).
/// </summary>
public static class Branding
{
    /// <summary>Nabu's own blue (Bootstrap's primary), used when a workspace has not chosen a colour.</summary>
    public const string DefaultColour = "#0d6efd";

    public const int ColourMaxLength = 7;

    public const int FooterMaxLength = 200;

    /// <summary>WCAG 2.2 AA for normal text (1.4.3).</summary>
    public const double MinimumTextContrast = 4.5;

    /// <summary>
    /// The colour as <c>#rrggbb</c> in lower case, from <c>#rgb</c> or <c>#rrggbb</c> (the <c>#</c> may be left out);
    /// null for an empty value. <paramref name="valid"/> is false when there is a value and it is not a colour.
    /// </summary>
    public static string? NormaliseColour(string? value, out bool valid)
    {
        valid = true;
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text[0] == '#')
        {
            text = text[1..];
        }

        if (text.Length is not (3 or 6) || !text.All(char.IsAsciiHexDigit))
        {
            valid = false;
            return null;
        }

        if (text.Length == 3)
        {
            text = string.Concat(text.Select(c => new string(c, 2)));
        }

        return "#" + text.ToLowerInvariant();
    }

    /// <summary>
    /// The footer text on one line: line breaks and runs of spaces become one space, control characters are dropped.
    /// Null when nothing is left.
    /// </summary>
    public static string? NormaliseFooter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string([.. w.Where(c => !char.IsControl(c))]))
            .Where(w => w.Length > 0);
        var text = string.Join(' ', words);
        return text.Length == 0 ? null : text;
    }

    /// <summary>The contrast ratio of two <c>#rrggbb</c> colours, from 1 to 21 (WCAG 2.2).</summary>
    public static double Contrast(string first, string second)
    {
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>
    /// BRD-01 (ADR 0075): whether text in <paramref name="colour"/> reads on white, which is also whether white text
    /// reads on it (the same ratio). The settings page warns when it does not: the app and exports then use a darker
    /// shade where text must be read (<see cref="ReadableOnWhite"/>, ADR 0066), and the colour can still be saved.
    /// </summary>
    public static bool ReadsOnWhite(string colour) => Contrast(colour, "#ffffff") >= MinimumTextContrast;

    /// <summary>
    /// A contrast ratio as people read it, with one decimal, rounded down so that a ratio just short of 4.5 never
    /// shows as 4.5.
    /// </summary>
    public static string FormatRatio(double ratio, IFormatProvider? provider) =>
        (Math.Floor(ratio * 10) / 10).ToString("0.0", provider);

    /// <summary>
    /// White if it reads on <paramref name="background"/> (4.5:1 or more), otherwise black, which then always does:
    /// the two ratios multiply to 21.
    /// </summary>
    public static string TextOn(string background) =>
        Contrast(background, "#ffffff") >= MinimumTextContrast ? "#ffffff" : "#000000";

    /// <summary>
    /// <paramref name="colour"/> if text in it reads on white (4.5:1 or more); otherwise the same hue made darker
    /// until it does.
    /// </summary>
    public static string ReadableOnWhite(string colour)
    {
        var (r, g, b) = Channels(colour);
        var current = colour;
        while (Contrast(current, "#ffffff") < MinimumTextContrast)
        {
            r = (int)(r * 0.9);
            g = (int)(g * 0.9);
            b = (int)(b * 0.9);
            current = string.Create(CultureInfo.InvariantCulture, $"#{r:x2}{g:x2}{b:x2}");
        }

        return current;
    }

    /// <summary>
    /// BRD-01: <paramref name="colour"/> if text in it reads on <paramref name="background"/>, a dark page (4.5:1 or
    /// more); otherwise the same hue made lighter, towards white, until it does.
    /// </summary>
    public static string ReadableOnDark(string colour, string background = DarkBackground)
    {
        var (r, g, b) = Channels(colour);
        var current = colour;
        while (Contrast(current, background) < MinimumTextContrast)
        {
            r += (int)Math.Ceiling((255 - r) * 0.1);
            g += (int)Math.Ceiling((255 - g) * 0.1);
            b += (int)Math.Ceiling((255 - b) * 0.1);
            current = string.Create(CultureInfo.InvariantCulture, $"#{r:x2}{g:x2}{b:x2}");
        }

        return current;
    }

    /// <summary>The page's background in dark mode (Bootstrap's dark body colour), which BRD-01's colours read on.</summary>
    public const string DarkBackground = "#212529";

    /// <summary>BRD-01: <paramref name="colour"/> made darker by <paramref name="factor"/> (0.85 is 15% darker), as for a hover.</summary>
    public static string Darker(string colour, double factor)
    {
        var (r, g, b) = Channels(colour);
        return string.Create(CultureInfo.InvariantCulture, $"#{(int)(r * factor):x2}{(int)(g * factor):x2}{(int)(b * factor):x2}");
    }

    /// <summary>BRD-01: <paramref name="colour"/> moved <paramref name="amount"/> of the way to white (0.2 is 20%), as for a hover in dark mode.</summary>
    public static string Lighter(string colour, double amount)
    {
        var (r, g, b) = Channels(colour);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"#{r + (int)((255 - r) * amount):x2}{g + (int)((255 - g) * amount):x2}{b + (int)((255 - b) * amount):x2}");
    }

    /// <summary>BRD-01: the colour's channels as CSS writes them in <c>rgba()</c>, such as <c>13, 110, 253</c>.</summary>
    public static string Rgb(string colour)
    {
        var (r, g, b) = Channels(colour);
        return string.Create(CultureInfo.InvariantCulture, $"{r}, {g}, {b}");
    }

    /// <summary>The colour without its <c>#</c>, upper case, as Word writes colours (<c>0D6EFD</c>).</summary>
    public static string Hex(string colour) => colour.TrimStart('#').ToUpperInvariant();

    /// <summary>WCAG 2.2 relative luminance of an sRGB colour.</summary>
    private static double Luminance(string colour)
    {
        var (r, g, b) = Channels(colour);
        return (0.2126 * Linear(r)) + (0.7152 * Linear(g)) + (0.0722 * Linear(b));

        static double Linear(int channel)
        {
            var c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
    }

    private static (int R, int G, int B) Channels(string colour)
    {
        var normalised = NormaliseColour(colour, out var valid);
        if (!valid || normalised is null)
        {
            throw new ArgumentException("Not a colour: " + colour, nameof(colour));
        }

        return (
            int.Parse(normalised.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(normalised.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(normalised.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }
}
